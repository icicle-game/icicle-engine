import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  memoryAssetSource,
} from "./asset.ts";
import {
  type Importer,
  ImporterKind,
  importAsset,
  type MaterialMapper,
  MaterialMapperKind,
} from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { schema } from "./schema.ts";

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};
const utf8 = (s: string) => new TextEncoder().encode(s);
const utf8Text = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

/** Upper-cases a text file; `#lines/<i>` is its line i. */
const upper: Importer<{ suffix: string }> = {
  id: "game.upper",
  version: 1,
  extensions: [".txt"],
  produces: ["game.text"],
  look: { label: "Loud Text", icon: "script" },
  settings: schema.object({ suffix: schema.string() }),
  defaults: { suffix: "" },
  async import(ctx) {
    const lines = utf8Text(await ctx.read(ctx.path))
      .toUpperCase()
      .split("\n");
    const assets: Record<string, Uint8Array> = { "": utf8(lines.join("\n") + ctx.settings.suffix) };
    for (const [i, line] of lines.entries()) assets[`lines/${i}`] = utf8(line);
    return assets;
  },
};

async function appWith(files: Record<string, string> | AssetSource, ...importers: Importer[]) {
  const source = "id" in files ? (files as AssetSource) : memoryAssetSource("game.files", files);
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetSourceKind, source);
      app.add(AssetKindKind, text);
      for (const i of importers) app.add(ImporterKind, i);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return app;
}

async function loaded(app: Awaited<ReturnType<typeof appWith>>, ref: string) {
  const handle = app.assets.load(ref);
  await app.assets.settled();
  app.step(0);
  return app.assets.info(handle).state === "ready"
    ? app.assets.get(handle)
    : app.assets.info(handle).error;
}

test("a file an Importer claims loads as the Baked Data it imports, by the name after #", async () => {
  const app = await appWith({ "a.txt": "ab\ncd", "a.md": "ab" }, upper);
  expect(await loaded(app, "game.text:a.txt")).toBe("AB\nCD");
  expect(await loaded(app, "game.text:a.txt#lines/1")).toBe("CD");
  expect(await loaded(app, "game.text:a.md")).toBe("ab");
  expect(await loaded(app, "game.text:a.txt#lines/9")).toBe(
    'Importer "game.upper" made no Asset "a.txt#lines/9"; it made "#lines/0", "#lines/1".',
  );
  expect(await loaded(app, "game.text:a.txt#constructor")).toBe(
    'Importer "game.upper" made no Asset "a.txt#constructor"; it made "#lines/0", "#lines/1".',
  );
});

test("a failed load writes an error log record with the Asset Path, the Importer and why", async () => {
  const app = await appWith({ "a.txt": "ab", "b.md": "x" }, upper);
  await loaded(app, "game.text:a.txt#lines/9");
  await loaded(app, "game.text:gone.md");
  expect(app.log.read({ level: "warn" }).records).toEqual([
    {
      frame: 0,
      level: "error",
      source: "icicle.applyAssetLoads",
      msg: 'Asset "game.text:a.txt#lines/9" failed to load: Importer "game.upper" made no Asset "a.txt#lines/9"; it made "#lines/0".',
      data: {
        ref: "game.text:a.txt#lines/9",
        path: "a.txt#lines/9",
        importer: "game.upper@1",
        error: 'Importer "game.upper" made no Asset "a.txt#lines/9"; it made "#lines/0".',
      },
    },
    {
      frame: 1,
      level: "error",
      source: "icicle.applyAssetLoads",
      msg: 'Asset "game.text:gone.md" failed to load: No file "gone.md".',
      data: { ref: "game.text:gone.md", path: "gone.md", error: 'No file "gone.md".' },
    },
  ]);
  expect(app.assets.info(1).importer).toBe("game.upper@1");
});

test("an Importer claims its endings in any letter case, as cameras and Windows write them; the path keeps its own", async () => {
  const files = { "IMG.TXT": "ab", "img.txt": "cd", "IMG.TXT.import.toml": 'suffix = "!"\n' };
  const app = await appWith(files, upper);
  expect(await loaded(app, "game.text:IMG.TXT")).toBe("AB!");
  expect(await loaded(app, "game.text:img.txt")).toBe("CD");
});

test("Import Settings come from the file's .import.toml, and a reload imports with changed ones", async () => {
  const files = { "a.txt": "ab", "a.txt.import.toml": 'suffix = "!"\n' };
  const app = await appWith(files, upper);
  expect(await loaded(app, "game.text:a.txt")).toBe("AB!");

  const store = app.world.resource(AssetsResource) as AssetStore;
  await store.write("a.txt.import.toml", utf8('importer = "game.upper@1"\nsuffix = "?"\n'));
  const a = app.assets.reload("game.text:a.txt");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(a)).toBe("AB?");
});

/** The files, except that reading `path` rejects with `error`; its writes are recorded. */
function failingAt(files: Record<string, string>, path: string, error: Error) {
  const held = memoryAssetSource("game.files", files);
  const written: string[] = [];
  const source: AssetSource = {
    ...held,
    read: (p) => (p === path ? Promise.reject(error) : held.read(p)),
    write: async (p, bytes) => {
      written.push(p);
      await held.write?.(p, bytes);
    },
  };
  return { source, written };
}

test("an .import.toml that exists but cannot be read fails the import, naming the file and why", async () => {
  const { source } = failingAt({ "a.txt": "ab" }, "a.txt.import.toml", new Error("disk on fire"));
  const app = await appWith(source, upper);
  expect(await loaded(app, "game.text:a.txt")).toBe(
    '"a.txt.import.toml" could not be read: disk on fire',
  );
});

test("a JSON .import.json beside the file is not read: the Importer's defaults apply", async () => {
  const app = await appWith({ "a.txt": "ab", "a.txt.import.json": '{ "suffix": "!" }' }, upper);
  expect(await loaded(app, "game.text:a.txt")).toBe("AB");
});

test("a read rejected with any error named NotFoundError counts as no .import.toml", async () => {
  const absent = new DOMException("gone", "NotFoundError");
  const { source } = failingAt({ "a.txt": "ab" }, "a.txt.import.toml", absent);
  expect(await loaded(await appWith(source, upper), "game.text:a.txt")).toBe("AB");
});

test("the import key changes with the Importer version, the Import Settings and every file read", async () => {
  const files = { "a.txt": "ab", "b.txt": "x" };
  const withDep: Importer<{ suffix: string }> = {
    ...upper,
    async import(ctx) {
      const [a, b] = await Promise.all([ctx.read(ctx.path), ctx.read("b.txt")]);
      return { "": new Uint8Array([...a, ...b]) };
    },
  };
  const source = memoryAssetSource("game.files", files);
  const run = (importer = withDep) => importAsset(importer, "a.txt", source.read);
  const first = await run();
  expect(first.reads).toEqual(["a.txt", "b.txt"]);
  // A SHA-256, in hex.
  expect(first.key).toMatch(/^[0-9a-f]{64}$/);
  expect((await run()).key).toBe(first.key);

  expect((await run({ ...withDep, version: 2 })).key).not.toBe(first.key);
  await source.write?.("b.txt", utf8("y"));
  const depChanged = await run();
  expect(depChanged.key).not.toBe(first.key);
  await source.write?.("a.txt.import.toml", utf8('suffix = ""\n'));
  expect((await run()).key).toBe(depChanged.key);
  await source.write?.("a.txt.import.toml", utf8('suffix = "!"\n'));
  expect((await run()).key).not.toBe(depChanged.key);
});

const lower: Importer<{ suffix: string }> = {
  ...upper,
  id: "acme.lower",
  async import(ctx) {
    return { "": utf8(utf8Text(await ctx.read(ctx.path)).toLowerCase()) };
  },
};
const game = definePlugin({
  name: "game",
  build(app) {
    app.add(AssetSourceKind, memoryAssetSource("game.files", { "a.txt": "aB", "a.md": "x" }));
    app.add(AssetKindKind, text).add(ImporterKind, upper);
  },
});

test("two Plugins that do not require each other cannot claim one extension", () => {
  const acme = definePlugin({ name: "acme", build: (app) => app.add(ImporterKind, lower) });
  expect(() => createApp({ plugins: [game, acme] })).toThrow(
    'Importers "game.upper" (Plugin "game") and "acme.lower" (Plugin "acme") both claim ".txt".',
  );
});

test("two Plugins that do not require each other cannot claim one extension in two letter cases", () => {
  const shout = { ...lower, extensions: [".TXT"] };
  const acme = definePlugin({ name: "acme", build: (app) => app.add(ImporterKind, shout) });
  expect(() => createApp({ plugins: [game, acme] })).toThrow('both claim ".TXT"');
});

test("an Asset Kind cannot claim an extension an Importer or another Asset Kind of an unrelated Plugin claims", () => {
  const notes = (id: string) => ({ ...text, id, extensions: [".acme.note.toml"] });
  const acme = definePlugin({
    name: "acme",
    build: (app) => app.add(AssetKindKind, notes("acme.note")),
  });
  const game = definePlugin({
    name: "game",
    build: (app) =>
      void app
        .add(AssetKindKind, text)
        .add(ImporterKind, { ...upper, extensions: [".acme.note.toml"] }),
  });
  const error = (() => {
    try {
      createApp({ plugins: [game, acme] });
    } catch (e) {
      return e;
    }
  })();
  expect(error).toMatchObject({
    issues: [{ code: "asset/extension-claimed", plugins: ["acme", "game"] }],
  });
  expect(String(error)).toContain(
    'Asset Kind "acme.note" (Plugin "acme") and Importer "game.upper" (Plugin "game") both claim ".acme.note.toml".',
  );

  const twice = definePlugin({
    name: "acme",
    build: (app) =>
      void app.add(AssetKindKind, notes("acme.note")).add(AssetKindKind, notes("acme.memo")),
  });
  expect(() => createApp({ plugins: [twice] })).toThrow(
    'Asset Kinds "acme.note" (Plugin "acme") and "acme.memo" (Plugin "acme") both claim ".acme.note.toml".',
  );
});

test("an outer Plugin replaces an Importer, but only with one producing the same Asset Kinds", async () => {
  const outer = (value: Importer<{ suffix: string }>) =>
    definePlugin({
      name: "acme",
      requires: [game],
      build: (app) => app.replace(ImporterKind, "game.upper", value),
    });
  const app = createApp({ plugins: [outer(lower)] });
  await app.start();
  const a = app.assets.load("game.text:a.txt");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(a)).toBe("ab");

  expect(() => createApp({ plugins: [outer({ ...lower, produces: ["acme.text"] })] })).toThrow(
    "it must produce the same Asset Kinds (game.text)",
  );
});

test.each([
  ["suffix = 1", 'Import Settings of "a.txt" are invalid: suffix must be a string.'],
  ['sufix = ""', 'Import Settings of "a.txt" are invalid: sufix is not a known property.'],
  ['suffix = "!"\nsuffix = "?"', '"a.txt.import.toml" is not TOML: line 2, column 1: '],
])("Import Settings %s fail the load", async (toml, message) => {
  const app = await appWith({ "a.txt": "ab", "a.txt.import.toml": toml }, upper);
  expect(await loaded(app, "game.text:a.txt")).toContain(message);
});

test("asset.importers lists the Importers with their Import Settings schema, defaults and the look they declare", async () => {
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  expect(await client.call("asset.importers")).toEqual({
    importers: [
      {
        id: "game.upper",
        version: 1,
        extensions: [".txt"],
        produces: ["game.text"],
        look: { label: "Loud Text", icon: "script" },
        settings: upper.settings.json,
        defaults: { suffix: "" },
      },
    ],
  });
});

test("asset.info shows the import behind an Asset, and a rewritten .import.toml after asset.reload", async () => {
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const settle = async () => {
    await app.assets.settled();
    app.step(0);
  };
  app.assets.load("game.text:a.txt#lines/0");
  app.assets.load("game.text:a.md");
  await settle();
  expect(await client.call("asset.info", { ref: "game.text:a.txt#lines/0" })).toEqual({
    ref: "game.text:a.txt#lines/0",
    path: "a.txt#lines/0",
    handle: 1,
    state: "ready",
    generation: 1,
    pending: false,
    importer: "game.upper@1",
    settings: { suffix: "" },
    dependencies: ["a.txt"],
    subAssets: ["lines/0"],
  });
  expect(await client.call("asset.info", { ref: "game.text:a.md" })).toEqual({
    ref: "game.text:a.md",
    path: "a.md",
    handle: 2,
    state: "ready",
    generation: 1,
    pending: false,
  });

  await client.call("asset.write", { path: "a.txt.import.toml", json: { suffix: "!" } });
  await client.call("asset.reload", { ref: "game.text:a.txt#lines/0" });
  await settle();
  expect(await client.call("asset.info", { ref: "game.text:a.txt#lines/0" })).toMatchObject({
    settings: { suffix: "!" },
  });
});

test("an Importer sees the enabled Material Mappers, and their versions are part of the import key", async () => {
  const mapper: MaterialMapper = {
    id: "game.toMaterial",
    version: 1,
    extension: "",
    map: (material) => ({ shadingModel: "game.flat@1", params: material }),
  };
  const mapping: Importer<{ suffix: string }> = {
    ...upper,
    async import(ctx) {
      const map = (m: MaterialMapper) =>
        JSON.stringify(m.map({ a: 1 }, { texture: () => undefined, warn() {} }));
      return { "": utf8(ctx.materialMappers.map(map).join()) };
    },
  };
  const app = createApp({
    plugins: [
      definePlugin({
        name: "game",
        build(app) {
          app.add(AssetSourceKind, memoryAssetSource("game.files", { "a.txt": "ab" }));
          app.add(AssetKindKind, text).add(ImporterKind, mapping).add(MaterialMapperKind, mapper);
        },
      }),
    ],
  });
  await app.start();
  const a = app.assets.load("game.text:a.txt");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(a)).toBe('{"shadingModel":"game.flat@1","params":{"a":1}}');

  const read = memoryAssetSource("game.files", { "a.txt": "ab" }).read;
  const key = async (mappers: MaterialMapper[]) =>
    (await importAsset(mapping, "a.txt", read, mappers)).key;
  expect(await key([mapper])).toBe(await key([mapper]));
  expect(await key([{ ...mapper, version: 2 }])).not.toBe(await key([mapper]));
});

test("an import's warnings come back with its result and show in asset.info", async () => {
  const warns: Importer<{ suffix: string }> = {
    ...upper,
    async import(ctx) {
      ctx.warn("tabs became spaces");
      return upper.import(ctx);
    },
  };
  const source = memoryAssetSource("game.files", { "a.txt": "ab" });
  expect((await importAsset(warns, "a.txt", source.read)).warnings).toEqual(["tabs became spaces"]);

  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build(app) {
          app.add(AssetSourceKind, memoryAssetSource("game.files", { "a.txt": "ab" }));
          app.add(AssetKindKind, text).add(ImporterKind, warns);
        },
      }),
    ],
  });
  await app.start();
  app.assets.load("game.text:a.txt");
  await app.assets.settled();
  app.step(0);
  const client = createInspectionClient(serveInspection(app));
  expect(await client.call("asset.info", { ref: "game.text:a.txt" })).toMatchObject({
    warnings: ["tabs became spaces"],
  });
});

/** Like `upper`, and also imports `#count`, the number of lines, of another kind. */
const split: Importer<{ suffix: string }> = {
  ...upper,
  id: "game.split",
  extensions: [".split"],
  produces: ["game.text", "game.count"],
  kindOf: (name) => (name === "count" ? "game.count" : "game.text"),
  async import(ctx) {
    const assets = await upper.import(ctx);
    return { ...assets, count: utf8(String(Object.keys(assets).length - 1)) };
  },
};

async function serving(files: Record<string, string>) {
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build(app) {
          app.add(AssetSourceKind, memoryAssetSource("game.files", files));
          app.add(AssetKindKind, text).add(ImporterKind, upper).add(ImporterKind, split);
        },
      }),
    ],
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  return { app, client };
}

test("asset.file reads a source file's Import Settings and lists every Asset it imports to, with its kind and state", async () => {
  const { app, client } = await serving({
    "a.split": "ab\ncd",
    "a.split.import.toml": 'suffix = "!"\n',
  });
  app.assets.load("game.text:a.split#lines/1");
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.file", { path: "./a.split" })).toEqual({
    path: "a.split",
    importer: "game.split@1",
    settings: { suffix: "!" },
    dependencies: ["a.split"],
    assets: [
      { ref: "game.text:a.split", path: "a.split", kind: "game.text" },
      { ref: "game.text:a.split#lines/0", path: "a.split#lines/0", kind: "game.text" },
      {
        ref: "game.text:a.split#lines/1",
        path: "a.split#lines/1",
        kind: "game.text",
        state: "ready",
      },
      { ref: "game.count:a.split#count", path: "a.split#count", kind: "game.count" },
    ],
  });
});

test("asset.file gives Import Settings the Importer rejects, and why the import failed", async () => {
  const { client } = await serving({ "a.txt": "ab", "a.txt.import.toml": "suffix = 1\n" });
  expect(await client.call("asset.file", { path: "a.txt" })).toEqual({
    path: "a.txt",
    importer: "game.upper@1",
    settings: { suffix: 1 },
    error: 'Import Settings of "a.txt" are invalid: suffix must be a string.',
    assets: [],
  });
});

test("asset.file still lists the Assets requested of a file whose import now fails, with their states", async () => {
  const { app, client } = await serving({ "a.txt": "ab" });
  app.assets.load("game.text:a.txt#lines/0");
  await app.assets.settled();
  app.step(0);
  await client.call("asset.write", { path: "a.txt.import.toml", json: { suffix: 1 } });
  expect((await client.call("asset.file", { path: "a.txt" })).assets).toEqual([
    { ref: "game.text:a.txt#lines/0", path: "a.txt#lines/0", kind: "game.text", state: "ready" },
  ]);
});

test("asset.file finds an import for each file an Importer claims, of the one kind it produces, and for no other file", async () => {
  const { client } = await serving({ "b.txt": "x", "notes.md": "" });
  expect(await client.call("asset.file", { path: "b.txt" })).toEqual({
    path: "b.txt",
    importer: "game.upper@1",
    settings: { suffix: "" },
    dependencies: ["b.txt"],
    assets: [
      { ref: "game.text:b.txt", path: "b.txt", kind: "game.text" },
      { ref: "game.text:b.txt#lines/0", path: "b.txt#lines/0", kind: "game.text" },
    ],
  });
  expect(await client.call("asset.file", { path: "notes.md" })).toEqual({
    path: "notes.md",
    assets: [],
  });
  for (const path of ["../b.txt", "b.txt#lines/0"]) {
    expect(await client.call("asset.file", { path }).catch((e) => e)).toMatchObject({
      kind: "icicle.invalid_params",
      path: "path",
    });
  }
});

/** Appends its `marks` to a text file. */
const marked: Importer<{ marks: string[] }> = {
  id: "game.marked",
  version: 1,
  extensions: [".marked"],
  produces: ["game.text"],
  settings: schema.object({ marks: schema.array(schema.string()) }),
  defaults: { marks: ["a", "b"] },
  import: async (ctx) => ({
    "": utf8(utf8Text(await ctx.read(ctx.path)) + ctx.settings.marks.join("")),
  }),
};

/** Its settings' schema lists `scale`, a float, before `name`. */
const scaled: Importer<{ scale: number; name: string }> = {
  id: "game.scaled",
  version: 1,
  extensions: [".scaled"],
  produces: ["game.text"],
  settings: schema.object({ scale: schema.number(), name: schema.string() }),
  defaults: { scale: 1, name: "" },
  import: async (ctx) => ({ "": await ctx.read(ctx.path) }),
};

async function configuring(files: Record<string, string> | AssetSource) {
  const source = "id" in files ? (files as AssetSource) : memoryAssetSource("game.files", files);
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build(app) {
          app.add(AssetSourceKind, source);
          app.add(AssetKindKind, text).add(ImporterKind, upper).add(ImporterKind, marked);
          app.add(ImporterKind, scaled);
        },
      }),
    ],
  });
  await app.start();
  return createInspectionClient(serveInspection(app));
}

test("asset.configure writes the settings as canonical TOML: keys in the schema's order, numbers as floats", async () => {
  const source = memoryAssetSource("game.files", { "m.scaled": "m" });
  const client = await configuring(source);
  await client.call("asset.configure", { path: "m.scaled", patch: { name: "n", scale: 2 } });
  expect(utf8Text(await source.read("m.scaled.import.toml"))).toBe('scale = 2.0\nname = "n"\n');
});

test("asset.configure changes the Import Settings in effect by a JSON Merge Patch, an array item by item", async () => {
  const client = await configuring({ "x.marked": "x", "a.txt": "ab" });
  expect(
    await client.call("asset.configure", { path: "x.marked", patch: { marks: { "1": "B" } } }),
  ).toEqual({ settings: { marks: ["a", "B"] }, reloaded: [] });
  const file = await client.call("asset.file", { path: "x.marked" });
  expect(file.settings).toEqual({ marks: ["a", "B"] });
  expect(file.error).toBeUndefined();
  // null deletes a setting, so the Importer's default takes its place.
  await client.call("asset.configure", { path: "a.txt", patch: { suffix: "!" } });
  expect(await client.call("asset.configure", { path: "a.txt", patch: { suffix: null } })).toEqual({
    settings: { suffix: "" },
    reloaded: [],
  });
  expect((await client.call("asset.file", { path: "a.txt" })).settings).toEqual({ suffix: "" });
});

test("asset.configure calls made together each keep the items they change", async () => {
  const client = await configuring({ "x.marked": "x" });
  await Promise.all([
    client.call("asset.configure", { path: "x.marked", patch: { marks: { "0": "A" } } }),
    client.call("asset.configure", { path: "x.marked", patch: { marks: { "1": "B" } } }),
  ]);
  expect((await client.call("asset.file", { path: "x.marked" })).settings).toEqual({
    marks: ["A", "B"],
  });
});

test("asset.configure fails for a file no Importer claims, and for an item the array lacks", async () => {
  const client = await configuring({ "x.marked": "x", "notes.md": "" });
  const fail = (params: object) => client.call("asset.configure", params as never).catch((e) => e);
  expect(await fail({ path: "notes.md", patch: {} })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "path",
  });
  expect(await fail({ path: "x.marked", patch: { marks: { "2": "c" } } })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "patch.marks[2]",
  });
  expect(await fail({ path: "x.marked", patch: [] })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "patch",
  });
});

test("asset.configure fails, and writes nothing, when the .import.toml exists but cannot be read", async () => {
  const { source, written } = failingAt(
    { "x.marked": "x" },
    "x.marked.import.toml",
    new Error("disk on fire"),
  );
  const client = await configuring(source);
  const failed = await client
    .call("asset.configure", { path: "x.marked", patch: { marks: { "1": "B" } } })
    .catch((e) => e);
  expect(failed).toMatchObject({
    kind: "icicle.method_failed",
    message:
      'Method "asset.configure" failed: "x.marked.import.toml" could not be read: disk on fire',
  });
  expect(written).toEqual([]);
});
