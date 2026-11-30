import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  memoryAssetSource,
} from "./asset.ts";
import type { JsonObject } from "./component.ts";
import { type Importer, ImporterKind } from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { schema } from "./schema.ts";
import { tomlText } from "./toml.ts";

const utf8 = (s: string) => new TextEncoder().encode(s);
const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};
/** An authored kind of `.game.note.toml` files. */
const note: AssetKind<string> = {
  ...text,
  id: "game.note",
  extensions: [".game.note.toml"],
  author: (json) => utf8(tomlText(json as JsonObject)),
};

/** Imports `x.pack` to three Assets, the texture from the `tex.txt` it reads too. */
const pack: Importer<{ upper: boolean }> = {
  id: "game.pack",
  version: 1,
  extensions: [".pack"],
  produces: ["game.text"],
  settings: schema.object({ upper: schema.boolean() }),
  defaults: { upper: false },
  async import(ctx) {
    const [file, tex] = await Promise.all([ctx.read(ctx.path), ctx.read("tex.txt")]);
    const cased = (b: Uint8Array) => {
      const s = new TextDecoder().decode(b);
      return utf8(ctx.settings.upper ? s.toUpperCase() : s);
    };
    return { "mesh/a": cased(file), "mesh/b": cased(file), "texture/t": cased(tex) };
  },
};

/** An App over memory files whose Asset Source tells of changes when `change` is called. */
async function watched(
  files: Record<string, string>,
  { prefix = "", gate }: { prefix?: string; gate?: (path: string) => Promise<void> } = {},
) {
  const memory = memoryAssetSource("game.files", files, prefix);
  const listeners = new Set<(paths: readonly string[]) => void>();
  const source: AssetSource = {
    ...memory,
    // What a read returns is the file as it was when the read began.
    read: async (path) => {
      const bytes = await memory.read(path);
      await gate?.(path);
      return bytes;
    },
    watch(onChange) {
      listeners.add(onChange);
      return () => void listeners.delete(onChange);
    },
  };
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build(app) {
          app
            .add(AssetSourceKind, source)
            .add(AssetKindKind, text)
            .add(AssetKindKind, note)
            .add(ImporterKind, pack);
        },
      }),
    ],
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  /** Rewrites the files, then tells of the paths. */
  const change = async (changed: Record<string, string>) => {
    for (const [path, s] of Object.entries(changed)) await memory.write?.(path, utf8(s));
    tell(...Object.keys(changed));
  };
  /** Tells of the paths, as a watcher does once a write lands. */
  const tell = (...paths: string[]) => {
    for (const l of listeners) l(paths);
  };
  const settle = async () => {
    await app.assets.settled();
    app.step(0);
  };
  return { app, client, change, tell, settle, listeners };
}

const reloads = async (client: Awaited<ReturnType<typeof watched>>["client"], since: number) =>
  (await client.call("asset.changes", { since })).events.map((e) => `${e.event} ${e.ref}`);

test("a changed file the import read reloads the loaded Assets of the file that read it, and no others, at the start of a Step", async () => {
  const { app, client, change, settle } = await watched({
    "x.pack": "pack",
    "tex.txt": "red",
    "y.txt": "why",
  });
  const t = app.assets.load("game.text:x.pack#texture/t");
  app.assets.load("game.text:x.pack#mesh/a");
  app.assets.load("game.text:y.txt");
  await settle();
  const { cursor } = await client.call("asset.changes", {});

  await change({ "tex.txt": "blue" });
  await app.assets.settled();
  expect(app.assets.get(t)).toBe("red");
  expect(await reloads(client, cursor)).toEqual([]);
  app.step(0);
  expect(app.assets.get(t)).toBe("blue");
  expect(await reloads(client, cursor)).toEqual([
    "reloaded game.text:x.pack#texture/t",
    "reloaded game.text:x.pack#mesh/a",
  ]);
});

test("a changed Import Settings file reloads the Assets of its source file with the new settings", async () => {
  const { app, client, change, settle } = await watched({ "x.pack": "pack", "tex.txt": "red" });
  const a = app.assets.load("game.text:x.pack#mesh/a");
  await settle();
  const { cursor } = await client.call("asset.changes", {});
  await change({ "x.pack.import.toml": "upper = true\n" });
  await settle();
  expect(app.assets.get(a)).toBe("PACK");
  expect(await reloads(client, cursor)).toEqual(["reloaded game.text:x.pack#mesh/a"]);
});

test("a change during an import makes the reload import afresh instead of sharing the import under way", async () => {
  const gate = Promise.withResolvers<void>();
  const read: string[] = [];
  const { app, change, settle } = await watched(
    { "x.pack": "pack", "tex.txt": "red" },
    {
      gate: (path) => {
        read.push(path);
        return gate.promise;
      },
    },
  );
  const a = app.assets.load("game.text:x.pack#mesh/a");
  await expect.poll(() => read).toContain("x.pack");
  await change({ "x.pack": "new" });
  gate.resolve();
  await settle();
  expect(app.assets.get(a)).toBe("new");
});

test("a disposed App stops listening to its Asset Sources", async () => {
  const { app, listeners } = await watched({});
  expect(listeners.size).toBe(1);
  await app.dispose();
  expect(listeners.size).toBe(0);
});

test("asset.file_changes reads, from a cursor, the paths the Asset Sources told of and those the App wrote, under their prefix", async () => {
  const { client, change } = await watched(
    { "x.pack": "pack", "tex.txt": "red" },
    { prefix: "lib/" },
  );
  expect(await client.call("asset.file_changes", {})).toEqual({ paths: [], cursor: 0 });
  await change({ "tex.txt": "blue", "new.txt": "hi" });
  const first = await client.call("asset.file_changes", {});
  expect(first).toEqual({ paths: ["lib/tex.txt", "lib/new.txt"], cursor: 2 });
  // A cursor of an App that ran longer, such as before a rebuild.
  expect(await client.call("asset.file_changes", { since: 500 })).toEqual(first);

  await client.call("asset.write", { path: "lib/./y.txt", base64: btoa("why") });
  await client.call("asset.configure", { path: "lib/x.pack", patch: { upper: true } });
  expect(await client.call("asset.file_changes", { since: first.cursor })).toEqual({
    paths: ["lib/y.txt", "lib/x.pack.import.toml"],
    cursor: 4,
  });
});

test("asset.move's files enter asset.file_changes, and a moved Asset reloads once under its new reference", async () => {
  const { app, client, settle } = await watched({ "y.txt": "why" });
  const y = app.assets.load("game.text:y.txt");
  await settle();
  await client.call("asset.move", { from: "y.txt", to: "z/y.txt" });
  expect((await client.call("asset.file_changes", {})).paths).toEqual(["y.txt", "z/y.txt"]);
  await settle();
  expect(app.assets.info(y)).toMatchObject({ ref: "game.text:z/y.txt", generation: 2 });
  expect(app.assets.get(y)).toBe("why");
});

test("the App's own write of a file reloads the Assets it feeds at the start of a Step, with no Asset Source telling of it", async () => {
  const { app, client, settle, listeners } = await watched({ "x.pack": "pack", "tex.txt": "red" });
  listeners.clear();
  const a = app.assets.load("game.text:x.pack#mesh/a");
  const t = app.assets.load("game.text:x.pack#texture/t");
  await settle();
  expect(await client.call("asset.write", { path: "tex.txt", base64: btoa("blue") })).toEqual({
    reloaded: [
      { ref: "game.text:x.pack#mesh/a", generation: 2 },
      { ref: "game.text:x.pack#texture/t", generation: 2 },
    ],
  });
  expect(await client.call("asset.configure", { path: "x.pack", patch: { upper: true } })).toEqual({
    settings: { upper: true },
    reloaded: [
      { ref: "game.text:x.pack#mesh/a", generation: 3 },
      { ref: "game.text:x.pack#texture/t", generation: 3 },
    ],
  });
  await settle();
  expect([app.assets.get(a), app.assets.get(t)]).toEqual(["PACK", "BLUE"]);
});

test("asset.delete of a file an import read reloads the Assets of the file that read it, and its paths enter asset.file_changes", async () => {
  const { app, client, settle, listeners } = await watched({ "x.pack": "pack", "tex.txt": "red" });
  listeners.clear();
  const a = app.assets.load("game.text:x.pack#mesh/a");
  await settle();
  expect((await client.call("asset.delete", { path: "tex.txt" })).reloaded).toEqual([
    { ref: "game.text:x.pack#mesh/a", generation: 2 },
  ]);
  expect((await client.call("asset.file_changes", {})).paths).toEqual(["tex.txt"]);
  await settle();
  expect(app.assets.info(a)).toMatchObject({ state: "failed", generation: 2 });
});

test("an Asset Source telling of the App's own write or delete, the file as the App left it, reloads nothing and adds no file change", async () => {
  const { app, client, tell, settle } = await watched({ "y.txt": "why", "z.txt": "zed" });
  const y = app.assets.load("game.text:y.txt");
  const z = app.assets.load("game.text:z.txt");
  await settle();
  await client.call("asset.write", { path: "y.txt", base64: btoa("new") });
  await client.call("asset.delete", { path: "z.txt" });
  await settle();
  const { cursor } = await client.call("asset.changes", {});
  const files = await client.call("asset.file_changes", {});

  tell("y.txt", "z.txt");
  await settle();
  expect(await reloads(client, cursor)).toEqual([]);
  expect(files.paths).toEqual(["y.txt", "z.txt"]);
  expect(await client.call("asset.file_changes", { since: files.cursor })).toEqual({
    paths: [],
    cursor: files.cursor,
  });
  expect(app.assets.info(y)).toMatchObject({ state: "ready", generation: 2 });
  expect(app.assets.info(z)).toMatchObject({ state: "failed", generation: 2 });
});

test("a file changed by someone else after the App wrote it reloads, and so does a later change once the echo was used", async () => {
  const { app, client, change, tell, settle } = await watched({ "y.txt": "why" });
  const y = app.assets.load("game.text:y.txt");
  await settle();
  await client.call("asset.write", { path: "y.txt", base64: btoa("mine") });
  await settle();
  await change({ "y.txt": "theirs" });
  await settle();
  expect(app.assets.get(y)).toBe("theirs");

  await client.call("asset.write", { path: "y.txt", base64: btoa("mine") });
  tell("y.txt");
  await settle();
  // The echo is used up: the same content told of again is a change.
  tell("y.txt");
  await settle();
  expect(app.assets.info(y).generation).toBe(5);
  expect(app.assets.get(y)).toBe("mine");
});

test("the echo of a write arriving after a preview leaves the preview's data", async () => {
  const { app, client, tell, settle } = await watched({ "n.game.note.toml": 'v = "old"\n' });
  const n = app.assets.load("game.note:n.game.note.toml");
  await settle();
  await client.call("asset.write", { path: "n.game.note.toml", json: { v: "A" } });
  await client.call("asset.preview", { ref: "game.note:n.game.note.toml", json: { v: "B" } });
  await settle();
  tell("n.game.note.toml");
  await settle();
  expect(app.assets.get(n)).toBe('v = "B"\n');
  expect(app.assets.info(n).previewed).toBe(true);
});
