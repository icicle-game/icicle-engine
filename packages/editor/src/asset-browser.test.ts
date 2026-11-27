// The test stands in for the Host: it builds an App, steps it in real time and serves it to the
// Editor's client.
import {
  type AnyPlugin,
  type App,
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  asset,
  ComponentKind,
  component,
  createApp,
  createInspectionClient,
  defineKind,
  definePlugin,
  drive,
  IcicleError,
  type Importer,
  ImporterKind,
  InspectionMethodKind,
  InspectionPlugin,
  inspectionMethod,
  memoryAssetSource,
  type Optional,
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
  writtenThumbnails.length = 0;
});

/** The references of the Thumbnails `render.thumbnail` wrote as files. */
const writtenThumbnails: string[] = [];

/**
 * Stands in for RenderPlugin's `render.thumbnail`: a ready `game.text` or `game.note` Asset's
 * Thumbnail is its text, as `preview.base64`, and a `game.list` Asset's that of the Assets it
 * names, joined by spaces, with `_` for each not ready; other Asset Kinds have no Thumbnailer.
 */
const thumbnail = inspectionMethod({
  id: "render.thumbnail",
  summary: "Draws a ready Asset as a Thumbnail.",
  effect: "read",
  params: schema.object({
    ref: schema.string(),
    size: schema.optional(schema.integer()),
    inline: schema.optional(schema.literal("preview")),
    file: schema.optional(schema.literal(false)),
  }),
  result: schema.raw<unknown>({}),
  handle({ ref, file }, app) {
    if (!/^game\.(text|list|note):/.test(ref)) {
      throw new IcicleError("icicle.unknown_name", "No Thumbnailer draws it.", { path: "ref" });
    }
    const handle = (app.world.resource(AssetsResource) as AssetStore).refs().indexOf(ref) + 1;
    const ready = handle > 0 && app.assets.info(handle).state === "ready";
    if (!ready || app.assets.info(handle).pending) {
      throw new IcicleError("icicle.bad_state", "Not ready.");
    }
    const { generation } = app.assets.info(handle);
    const refs = (app.world.resource(AssetsResource) as AssetStore).refs();
    const drawn = (ref: string): string => {
      const handle = refs.indexOf(ref) + 1;
      if (handle === 0 || app.assets.info(handle).state !== "ready") return "_";
      const data = app.assets.get(handle) as string;
      return ref.startsWith("game.list:") ? data.split(" ").map(drawn).join(" ") : data;
    };
    const base64 = drawn(ref);
    if (file !== false) writtenThumbnails.push(ref);
    return { ref, generation, preview: { width: 1, height: 1, base64 } };
  },
});

const Thumbnails = definePlugin({
  name: "icicle.test_thumbnails",
  build: (app) => void app.add(InspectionMethodKind, thumbnail),
});

/** Stands in for render's Thumbnailer kind, which the Editor cannot import; one object, as one engine has. */
const ThumbnailerKind = defineKind<{ id: string }>("icicle.thumbnailer", { verbs: ["add"] });

/** A Thumbnailer of `game.text` Assets, as the Registry Report lists it. */
const TextThumbnailer = definePlugin({
  name: "game.thumbnailer",
  build: (app) =>
    void app.add(ThumbnailerKind, {
      id: "game.text",
    }),
});

/** Serves the App with its Steps run by the test (`driven` false) or in real time. */
async function browse(
  files: Record<string, string>,
  importers: (typeof upper)[] = [],
  plugins: AnyPlugin[] = [],
  driven = true,
) {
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
  const app = createApp({ plugins: [InspectionPlugin, game, ...plugins] });
  await app.start();
  if (driven) {
    drive(app, (step) => setTimeout(() => step(performance.now()), 1));
    stops.push(() => stopDriver(app));
  }
  /** The asset.changes notifications held back, as if still on their way; none while undefined. */
  let late: Optional<string[]>;
  // The Editor's one connection: asset.changes notifications reach the browser, as in the panel.
  const notify = (message: string) =>
    late ? late.push(message) : browser.changed(JSON.parse(message).params.result.events);
  /** Holds back the asset.changes notifications until the returned function delivers them. */
  const delay = () => {
    late = [];
    return () => {
      const held = late ?? [];
      late = undefined;
      for (const message of held) notify(message);
    };
  };
  let send = serveInspection(app, { notify });
  /** The calls answered with an error. */
  const failed: string[] = [];
  /** The method of each call sent, in order. */
  const sent: string[] = [];
  /** Methods whose answers wait until the test releases them. */
  const held = new Map<string, Promise<void>>();
  const client = createInspectionClient(async (message) => {
    const { method } = JSON.parse(message);
    sent.push(method);
    const answer = await send(message);
    await held.get(method);
    if (answer !== undefined && JSON.parse(answer).error) failed.push(answer);
    return answer;
  });
  /** Holds back the answers to `method` until the returned function is called. */
  const hold = (method: string) => {
    const { promise, resolve } = Promise.withResolvers<void>();
    held.set(method, promise);
    return () => {
      held.delete(method);
      resolve();
    };
  };
  const browser = assetBrowser(client);
  await client.call("rpc.subscribe", { method: "asset.changes" });
  await browser.load();
  /**
   * Swaps in a new App of the same Game for the client, as host.rebuild_app does, and stops the
   * old one's Driver; the test runs the new App's Steps.
   */
  const rebuild = async () => {
    for (const stop of stops.splice(0)) stop();
    const next = createApp({ plugins: [InspectionPlugin, game, ...plugins] });
    await next.start();
    send = serveInspection(next, { notify });
    await client.call("rpc.subscribe", { method: "asset.changes" });
    return next;
  };
  return { app, client, browser, failed, sent, hold, delay, rebuild };
}

/** Runs one Step of `app` once its Asset loads have settled. */
async function stepped(app: App): Promise<void> {
  await (app.world.resource(AssetsResource) as AssetStore).settled();
  app.step(0);
}

const tick = () => new Promise((resolve) => setTimeout(resolve, 1));

test("the asset browser lists the source files, not their Import Settings files", async () => {
  const { browser } = await browse({
    "notes/a.txt": "ab",
    "notes/a.txt.iimport": "",
    "scenes/main.iscene": "{}",
  });
  expect(browser.paths()).toEqual(["notes/a.txt", "scenes/main.iscene"]);
});

test("selecting a file an Importer claims shows its import without requesting its Asset", async () => {
  const { client, browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  expect(browser.selected()).toBe("a.txt");
  expect(browser.importer()?.id).toBe("game.upper");
  expect(browser.file()).toEqual({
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
    .poll(() => browser.file()?.assets)
    .toEqual([{ path: "a.txt", kind: "game.text", state: "ready" }]);
  await client.call("asset.release", { ref: "game.text:a.txt" });
  await expect
    .poll(() => browser.file()?.assets)
    .toEqual([{ path: "a.txt", kind: "game.text", state: "released" }]);
});

test("changing an Import Setting writes the file's Import Settings and imports the App's Assets of it again", async () => {
  const { app, browser, sent } = await browse({ "a.txt": "ab" });
  const a = app.assets.load("game.text:a.txt");
  await browser.select("a.txt");
  await browser.configure({ suffix: "!" });
  expect(browser.file()).toMatchObject({
    settings: { suffix: "!", loud: true },
    assets: [{ path: "a.txt", kind: "game.text", state: "ready" }],
  });
  expect(app.assets.get(a)).toBe("AB!");
  // Writing the Import Settings reloads them, so the browser asks for no other reload.
  expect(sent).not.toContain("asset.reload");
});

test("reimporting a file imports again the Assets of it the App requested, and resolves once they take effect", async () => {
  const { app, browser, sent } = await browse({ "a.txt": "ab", "b.txt": "cd" });
  const a = app.assets.load("game.text:a.txt");
  await expect.poll(() => app.assets.info(a).state).toBe("ready");
  const before = app.assets.info(a).generation;
  await browser.reimport("a.txt");
  expect(app.assets.info(a)).toMatchObject({ state: "ready", generation: before + 1 });
  expect(app.assets.info(a).pending).toBeFalsy();
  expect(sent.filter((m) => m === "asset.reload")).toHaveLength(1);
});

test("an Import Setting changed before the last change's import finished keeps that change", async () => {
  const { browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  await Promise.all([browser.configure({ suffix: "!" }), browser.configure({ loud: false })]);
  expect(browser.file()).toMatchObject({ settings: { suffix: "!", loud: false } });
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
  const { client, browser } = await browse({ "x.marked": "x" }, [marked]);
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
  expect(browser.file()).toMatchObject({
    settings: { suffix: 3 },
    error: expect.stringContaining("suffix"),
    assets: [{ path: "a.txt", kind: "game.text", state: "failed" }],
  });
  await browser.configure({ suffix: "?" });
  expect(browser.file()).toMatchObject({
    settings: { suffix: "?" },
    assets: [{ path: "a.txt", kind: "game.text", state: "ready" }],
  });
  expect(browser.file()?.error).toBeUndefined();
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
  const { browser } = await browse({ "notes.md": "{}", "a.both": "ab" }, [both]);
  await browser.select("a.both");
  expect(browser.importer()?.id).toBe("game.both");
  expect(browser.file()?.assets).toEqual([
    { path: "a.both", kind: "game.text" },
    { path: "a.both#count", kind: "game.count" },
  ]);
  await browser.select("notes.md");
  expect(browser.importer()).toBeUndefined();
  expect(browser.file()).toEqual({ path: "notes.md", assets: [] });
});

test("each file shows the Thumbnail of its first Asset a Thumbnailer draws, requesting it first, and again after it reloads", async () => {
  const both = {
    ...upper,
    id: "game.both",
    extensions: [".both"],
    produces: ["game.count", "game.text"],
    kindOf: (name: string) => (name === "" ? "game.count" : "game.text"),
    import: async () => ({ "": new Uint8Array(), words: new TextEncoder().encode("BOTH") }),
  };
  const { app, client, browser } = await browse(
    { "a.txt": "ab", "b.both": "", "main.iscene": "{}" },
    [both],
    [Thumbnails, TextThumbnailer],
  );
  for (const path of browser.paths()) void browser.view(path, true);
  await expect
    .poll(() => browser.thumbnails())
    .toEqual(
      new Map([
        ["a.txt", "data:image/png;base64,AB"],
        ["b.both", "data:image/png;base64,BOTH"],
      ]),
    );
  // An Asset an agent reloads after its source changed shows the new data.
  await (app.world.resource(AssetsResource) as AssetStore).write(
    "a.txt",
    new TextEncoder().encode("cd"),
  );
  await client.call("asset.reload", { ref: "game.text:a.txt" });
  await expect.poll(() => browser.thumbnails().get("a.txt")).toBe("data:image/png;base64,CD");
});

test("a Thumbnail drawn as an Import Setting changes waits for the reload to take effect, so no call fails", async () => {
  const { app, browser, failed } = await browse(
    { "a.txt": "ab" },
    [],
    [Thumbnails, TextThumbnailer],
    false,
  );
  const store = app.world.resource(AssetsResource) as AssetStore;
  const step = async () => {
    await store.settled();
    app.step(0);
  };
  void browser.view("a.txt", true);
  await expect.poll(() => store.refs()).toEqual(["game.text:a.txt"]);
  await browser.select("a.txt");
  // The load takes effect, the browser hears it, and the Import Setting changes as it draws.
  await step();
  let configured = false;
  const configuring = browser.configure({ suffix: "!" }).then(() => {
    configured = true;
  });
  while (!configured) {
    await step();
    await new Promise((resolve) => setTimeout(resolve, 1));
  }
  await configuring;
  await expect.poll(() => browser.thumbnails().get("a.txt")).toBe("data:image/png;base64,AB!");
  expect(failed).toEqual([]);
});

test("after the App is rebuilt, an import waits for the new App's request to take effect, not the old App's generations", async () => {
  const { app, browser, rebuild } = await browse({ "a.txt": "ab" });
  app.assets.load("game.text:a.txt");
  await browser.select("a.txt");
  // The old App counts several requests of the Asset.
  for (const suffix of ["1", "2", "3"]) await browser.configure({ suffix });
  const next = await rebuild();
  const a = next.assets.load("game.text:a.txt");
  await stepped(next);
  await browser.load();
  let configured = false;
  const configuring = browser.configure({ suffix: "!" }).then(() => {
    configured = true;
  });
  for (let i = 0; i < 20; i++) await tick();
  expect(configured).toBe(false);
  while (!configured) {
    await stepped(next);
    await tick();
  }
  await configuring;
  expect(next.assets.get(a)).toBe("AB!");
});

test("an import still waiting on the old App when it is rebuilt stops waiting, so later changes go on", async () => {
  const { app, browser, rebuild } = await browse({ "a.txt": "ab" }, [], [], false);
  app.assets.load("game.text:a.txt");
  await stepped(app);
  await browser.select("a.txt");
  await expect.poll(() => browser.file()?.assets).toMatchObject([{ state: "ready" }]);
  // The old App never steps again, so this reload never takes effect there.
  const stranded = browser.configure({ suffix: "?" });
  for (let i = 0; i < 5; i++) await tick();
  const next = await rebuild();
  const a = next.assets.load("game.text:a.txt");
  await stepped(next);
  await browser.load();
  await stranded;
  let configured = false;
  const configuring = browser.configure({ suffix: "!" }).then(() => {
    configured = true;
  });
  while (!configured) {
    await stepped(next);
    await tick();
  }
  await configuring;
  expect(next.assets.get(a)).toBe("AB!");
});

test("a closed browser makes no more calls, and closing resolves once the calls it made are answered", async () => {
  const { browser, sent, hold } = await browse(
    { "a.txt": "ab", "b.txt": "cd", "c.txt": "ef" },
    [],
    [Thumbnails, TextThumbnailer],
    false,
  );
  const release = hold("asset.info");
  void browser.view("a.txt", true);
  void browser.view("b.txt", true);
  await expect.poll(() => sent).toContain("asset.info");
  let closed = false;
  const closing = browser.close().then(() => {
    closed = true;
  });
  const before = sent.length;
  await tick();
  expect(closed).toBe(false);
  release();
  await closing;
  // Not the queued drawing of b.txt, a load that takes effect, a file coming into view or one leaving it.
  browser.changed([{ ref: "game.text:a.txt", handle: 1, generation: 1, event: "loaded" }]);
  await browser.view("c.txt", true);
  await browser.view("a.txt", false);
  await tick();
  expect(sent.slice(before)).toEqual([]);
});

test("closing stops a drawing waiting for its load to take effect, so what waits behind it settles", {
  timeout: 5000,
}, async () => {
  const { browser, sent, hold } = await browse(
    { "b.txt": "cd" },
    [],
    [Thumbnails, TextThumbnailer],
    false,
  );
  const release = hold("asset.info");
  void browser.view("b.txt", true);
  await expect.poll(() => sent).toContain("asset.info");
  const closing = browser.close();
  release();
  await closing;
  // No Step runs, so b.txt's load never takes effect.
  await browser.view("b.txt", false);
});

test("only the files in view request their Assets and show Thumbnails", async () => {
  const files = Object.fromEntries(
    Array.from({ length: 20 }, (_, i) => [`t${String(i).padStart(2, "0")}.txt`, `t${i}`]),
  );
  const { app, browser } = await browse(files, [], [Thumbnails, TextThumbnailer]);
  void browser.view("t03.txt", true);
  void browser.view("t04.txt", true);
  await expect
    .poll(() => browser.thumbnails())
    .toEqual(
      new Map([
        ["t03.txt", "data:image/png;base64,T3"],
        ["t04.txt", "data:image/png;base64,T4"],
      ]),
    );
  const store = app.world.resource(AssetsResource) as AssetStore;
  // The two rows request their Assets at once, in either order.
  expect([...store.refs()].sort()).toEqual(["game.text:t03.txt", "game.text:t04.txt"]);
});

test("Thumbnails that change in the same read of the asset changes all change", async () => {
  const { browser } = await browse(
    { "a.txt": "a", "b.txt": "b", "c.txt": "c" },
    [],
    [Thumbnails, TextThumbnailer],
  );
  for (const path of browser.paths()) void browser.view(path, true);
  await expect.poll(() => browser.thumbnails().size).toBe(3);

  browser.changed([
    { ref: "game.text:a.txt", handle: 1, generation: 9, event: "failed" },
    { ref: "game.text:b.txt", handle: 2, generation: 9, event: "failed" },
  ]);

  expect(browser.thumbnails()).toEqual(new Map([["c.txt", "data:image/png;base64,C"]]));
});

test("a rename in the asset changes leaves the Thumbnails as they are", async () => {
  const { browser } = await browse({ "a.txt": "a" }, [], [Thumbnails, TextThumbnailer]);
  void browser.view("a.txt", true);
  await expect.poll(() => browser.thumbnails().size).toBe(1);

  browser.changed([
    { ref: "game.text:a.txt", handle: 1, generation: 1, event: "renamed", from: "game.text:z.txt" },
  ]);

  expect(browser.thumbnails()).toEqual(new Map([["a.txt", "data:image/png;base64,A"]]));
});

/** Authored `.note` files, whose Asset is their text, with a Thumbnailer. */
const Notes = definePlugin({
  name: "game.notes",
  build: (app) =>
    void app
      .add(AssetKindKind, {
        id: "game.note",
        extensions: [".note"],
        decode: (bytes: Uint8Array) => new TextDecoder().decode(bytes),
        author: (json: unknown) => new TextEncoder().encode(JSON.stringify(json)),
      })
      .add(ThumbnailerKind, {
        id: "game.note",
      }),
});

test("a new file takes its name, or the first number after it that no file in its folder has, and is listed", async () => {
  const { app, browser } = await browse({ "New Note.note": "{}" }, [], [Notes]);
  expect(await browser.create("", "New Note", ".note", { a: 1 })).toBe("New Note 2.note");
  expect(await browser.create("sub", "New Note", ".note", {})).toBe("sub/New Note.note");
  // A file written since the files were listed takes the name first; the next number is tried.
  const store = app.world.resource(AssetsResource) as AssetStore;
  await store.write("New Note 3.note", new TextEncoder().encode("{}"));
  expect(await browser.create("", "New Note", ".note", {})).toBe("New Note 4.note");
  expect(browser.paths()).toEqual([
    "New Note 2.note",
    "New Note 3.note",
    "New Note 4.note",
    "New Note.note",
    "sub/New Note.note",
  ]);
  expect(new TextDecoder().decode(await store.read("New Note 2.note"))).toBe('{"a":1}');
});

test("a copy of an authored file goes beside it, numbered from 2", async () => {
  const { app, browser } = await browse({ "n/rock.note": '{ "a": 1 }' }, [], [Notes]);
  expect(await browser.duplicate("n/rock.note")).toBe("n/rock 2.note");
  expect(await browser.duplicate("n/rock.note")).toBe("n/rock 3.note");
  const store = app.world.resource(AssetsResource) as AssetStore;
  expect(new TextDecoder().decode(await store.read("n/rock 3.note"))).toBe('{"a":1}');
});

test("a moved file is listed at its new place and stays selected there", async () => {
  const { browser } = await browse({ "a.txt": "ab", "b.txt": "cd" });
  await browser.select("a.txt");
  const moved = await browser.move("a.txt", "sub/c.txt");
  expect(moved.moved).toEqual([{ from: "a.txt", to: "sub/c.txt" }]);
  expect(browser.paths()).toEqual(["b.txt", "sub/c.txt"]);
  expect(browser.selected()).toBe("sub/c.txt");
  await browser.move("sub", "deep/sub");
  expect(browser.selected()).toBe("deep/sub/c.txt");
});

test("a deletion tried first changes nothing; done, its files leave the list and the Selection", async () => {
  const { browser } = await browse({ "a.txt": "ab", "a.txt.iimport": "", "b.txt": "cd" });
  await browser.select("a.txt");
  expect(await browser.remove("a.txt", true)).toMatchObject({
    deleted: ["a.txt", "a.txt.iimport"],
  });
  expect(browser.paths()).toEqual(["a.txt", "b.txt"]);
  await browser.remove("a.txt");
  expect(browser.paths()).toEqual(["b.txt"]);
  expect(browser.selected()).toBeUndefined();
});

test("an authored file shows the Thumbnail of its own Asset, drawn with no call failing and no file written", async () => {
  const { browser, failed } = await browse(
    { "a.note": "hi", "b.txt": "b" },
    [],
    [Thumbnails, TextThumbnailer, Notes],
  );
  await Promise.all([browser.view("a.note", true), browser.view("b.txt", true)]);
  await expect
    .poll(() => browser.thumbnails())
    .toEqual(
      new Map([
        ["a.note", "data:image/png;base64,hi"],
        ["b.txt", "data:image/png;base64,B"],
      ]),
    );
  expect(writtenThumbnails).toEqual([]);
  expect(failed).toEqual([]);
  expect(browser.claim("a.note")).toEqual({ kind: "game.note" });
  expect(browser.claim("b.txt")).toMatchObject({ importer: { id: "game.upper" } });
  expect(browser.claim("c.md")).toBeUndefined();
});

test("loads that take effect together draw a file's Thumbnail again once", async () => {
  const { browser, sent } = await browse({ "a.txt": "a" }, [], [Thumbnails, TextThumbnailer]);
  await browser.view("a.txt", true);
  await expect.poll(() => browser.thumbnails().size).toBe(1);
  // The drawing its first load took effect with is over.
  for (let i = 0; i < 20; i++) await tick();
  const before = sent.length;
  const reloaded = {
    ref: "game.text:a.txt",
    handle: 1,
    generation: 1,
    event: "reloaded" as const,
  };
  browser.changed([reloaded]);
  browser.changed([reloaded]);
  browser.changed([reloaded]);
  await expect.poll(() => sent.slice(before)).toContain("render.thumbnail");
  for (let i = 0; i < 10; i++) await tick();
  expect(sent.slice(before).filter((m) => m === "render.thumbnail")).toHaveLength(1);
});

test("files the asset file changes tell of are listed again, and the selected file's import read again", async () => {
  const { app, browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  const store = app.world.resource(AssetsResource) as AssetStore;
  await store.write("b.txt", new TextEncoder().encode("cd"));
  await store.write("b.txt.iimport", new TextEncoder().encode(""));
  await store.write("a.txt.iimport", new TextEncoder().encode('suffix = "!"\n'));
  await browser.filesChanged(["b.txt", "b.txt.iimport", "a.txt.iimport"]);
  expect(browser.paths()).toEqual(["a.txt", "b.txt"]);
  expect(browser.file()?.settings).toEqual({ suffix: "!", loud: true });
});

const Label = component("game.Label", 1, { text: asset("game.text") });
const Labels = definePlugin({
  name: "game.labels",
  build: (app) => void app.add(ComponentKind, Label),
});

test("a file leaving view releases the Asset the browser requested for it, unless another client requested it first or something refers to it", async () => {
  const { app, client, browser } = await browse(
    { "a.txt": "a", "b.txt": "b", "c.txt": "c" },
    [],
    [Thumbnails, TextThumbnailer, Labels],
  );
  // An agent requested b.txt.
  await client.call("asset.load", { ref: "game.text:b.txt" });
  const paths = ["a.txt", "b.txt", "c.txt"];
  await Promise.all(paths.map((path) => browser.view(path, true)));
  expect(browser.thumbnails().size).toBe(3);
  // An Entity refers to c.txt.
  app.world.spawn([Label, { text: app.assets.load("game.text:c.txt") }]);

  await Promise.all(paths.map((path) => browser.view(path, false)));
  const info = (path: string) => client.call("asset.info", { ref: `game.text:${path}` });
  await expect.poll(async () => (await info("a.txt")).state).toBe("released");
  expect(await info("b.txt")).toMatchObject({ state: "ready", pending: false });
  expect(await info("c.txt")).toMatchObject({ state: "ready", pending: false });
});

/** Loads with it the Assets its lines name. */
const list: AssetKind<string> = {
  id: "game.list",
  decode(bytes, ctx) {
    const text = new TextDecoder().decode(bytes);
    for (const ref of text.split(" ")) ctx.load(ref);
    return text;
  },
};
const Lists = definePlugin({
  name: "game.lists",
  build: (app) =>
    void app
      .add(AssetKindKind, list)
      .add(ImporterKind, {
        ...upper,
        id: "game.lister",
        extensions: [".list"],
        produces: ["game.list"],
        import: async (ctx: { path: string; read(path: string): Promise<Uint8Array> }) => ({
          "": await ctx.read(ctx.path),
        }),
      } as unknown as typeof upper)
      .add(ThumbnailerKind, {
        id: "game.list",
      }),
});

test("a file leaving view also releases what only its Asset loaded, but not the Assets of files still in view", async () => {
  const { client, browser } = await browse(
    { "x.list": "game.text:a.txt game.text:b.txt", "a.txt": "a", "b.txt": "b" },
    [],
    [Thumbnails, TextThumbnailer, Lists],
  );
  await Promise.all([browser.view("x.list", true), browser.view("a.txt", true)]);
  expect([...browser.thumbnails().keys()].sort()).toEqual(["a.txt", "x.list"]);

  await browser.view("x.list", false);
  const info = (ref: string) => client.call("asset.info", { ref });
  await expect.poll(async () => (await info("game.list:x.list")).state).toBe("released");
  expect(await info("game.text:b.txt")).toMatchObject({ state: "released", pending: false });
  expect(await info("game.text:a.txt")).toMatchObject({ state: "ready", pending: false });
});

test("a file that left view hears its Asset reload without requesting it again, so its release takes effect", async () => {
  const { app, client, browser, sent, delay } = await browse(
    { "a.txt": "ab" },
    [],
    [Thumbnails, TextThumbnailer],
    false,
  );
  const viewing = browser.view("a.txt", true);
  while (!browser.thumbnails().has("a.txt")) {
    await stepped(app);
    await tick();
  }
  await viewing;
  // The reload takes effect, and the browser hears it only after the row left view.
  const deliver = delay();
  await client.call("asset.reload", { ref: "game.text:a.txt" });
  await stepped(app);
  await browser.view("a.txt", false);
  const left = sent.length;
  deliver();
  for (let i = 0; i < 5; i++) await tick();
  await stepped(app);
  expect(sent.slice(left)).not.toContain("asset.load");
  expect(app.assets.info(1)).toMatchObject({ state: "released", pending: false });
});

test("a file in view whose Asset loaded a reloaded Asset, directly or through others, shows its Thumbnail drawn again", async () => {
  const { app, client, browser } = await browse(
    { "y.list": "game.list:x.list", "x.list": "game.text:a.txt", "a.txt": "a" },
    [],
    [Thumbnails, TextThumbnailer, Lists],
  );
  await browser.view("y.list", true);
  await expect.poll(() => browser.thumbnails().get("y.list")).toBe("data:image/png;base64,A");
  await (app.world.resource(AssetsResource) as AssetStore).write(
    "a.txt",
    new TextEncoder().encode("b"),
  );
  await client.call("asset.reload", { ref: "game.text:a.txt" });
  await expect.poll(() => browser.thumbnails().get("y.list")).toBe("data:image/png;base64,B");
});

test("a file in view whose Asset loaded another shows its Thumbnail drawn again once that one loads", async () => {
  const decoded = Promise.withResolvers<void>();
  const Slow = definePlugin({
    name: "game.slow",
    build: (app) =>
      void app.replace(AssetKindKind, text.id, {
        ...text,
        decode: async (bytes, ctx) => {
          await decoded.promise;
          return text.decode(bytes, ctx);
        },
      }),
  });
  const { browser } = await browse(
    { "x.list": "game.text:a.txt", "a.txt": "a" },
    [],
    [Thumbnails, TextThumbnailer, Lists, Slow],
  );
  await browser.view("x.list", true);
  expect(browser.thumbnails().get("x.list")).toBe("data:image/png;base64,_");
  decoded.resolve();
  await expect.poll(() => browser.thumbnails().get("x.list")).toBe("data:image/png;base64,A");
});

test("after the App is rebuilt, a file leaving view keeps the Asset another client requested of the new App", async () => {
  const { browser, rebuild } = await browse({ "a.txt": "ab" }, [], [Thumbnails, TextThumbnailer]);
  await browser.view("a.txt", true);
  const next = await rebuild();
  const a = next.assets.load("game.text:a.txt");
  await browser.load();
  let left = false;
  const leaving = browser.view("a.txt", false).then(() => {
    left = true;
  });
  while (!left) {
    await stepped(next);
    await tick();
  }
  await leaving;
  expect(next.assets.info(a)).toMatchObject({ state: "ready", pending: false });
});
