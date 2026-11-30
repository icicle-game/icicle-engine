import type { Optional } from "@icicle-engine/types";
import { afterEach, expect, test, vi } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  memoryAssetSource,
  NotFoundError,
} from "./asset.ts";
import {
  type Importer,
  ImporterKind,
  type MaterialMapper,
  MaterialMapperKind,
} from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type Host, type HostFiles } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { schema } from "./schema.ts";

const utf8 = (s: string) => new TextEncoder().encode(s);
const bytesKind: AssetKind<Uint8Array> = { id: "game.bytes", decode: (bytes) => bytes.slice() };

/** Imports `x.pack` to five Assets, reading `tex.bin` too; counts its runs. */
function counting(overrides: Partial<Importer<{ scale: number }>> = {}) {
  const runs = { count: 0 };
  const importer: Importer<{ scale: number }> = {
    id: "game.pack",
    version: 1,
    extensions: [".pack"],
    produces: ["game.bytes"],
    settings: schema.object({ scale: schema.number() }),
    defaults: { scale: 1 },
    async import(ctx) {
      runs.count++;
      const [pack, tex] = await Promise.all([ctx.read(ctx.path), ctx.read("tex.bin")]);
      const scaled = (b: Uint8Array) => b.map((x) => x * ctx.settings.scale);
      return {
        "": scaled(pack),
        "mesh/a": scaled(pack.subarray(0, 2)),
        "mesh/b": new Uint8Array([0, 255, 10, 13]),
        "texture/t": scaled(tex),
        empty: new Uint8Array(),
      };
    },
    ...overrides,
  };
  return { importer, runs };
}

const refs = ["", "#mesh/a", "#mesh/b", "#texture/t", "#empty"].map((n) => `game.bytes:x.pack${n}`);

function memoryFiles(files = new Map<string, Uint8Array>()): HostFiles & {
  files: Map<string, Uint8Array>;
} {
  return {
    files,
    read: async (path) => {
      const file = files.get(path);
      if (!file) throw new NotFoundError(`No file "${path}".`);
      return file.slice();
    },
    write: async (path, bytes) => void files.set(path, bytes.slice()),
    list: async (dir) => [...files.keys()].filter((p) => p.startsWith(dir)),
  };
}

const hostWith = (files?: HostFiles): Host => ({
  sharedMemory: false,
  threads: false,
  canBlock: true,
  coreBudget: 1,
  ...(files && { files }),
});

const sourceFiles = () => ({ "x.pack": new Uint8Array([1, 2, 3]), "tex.bin": new Uint8Array([7]) });

interface LoadOptions {
  importer: Importer<{ scale: number }>;
  files?: HostFiles;
  assets?: Record<string, Uint8Array | string>;
  mappers?: MaterialMapper[];
  kind?: AssetKind<Uint8Array>;
}

async function loadAll(options: LoadOptions) {
  const app = createApp({
    host: hostWith(options.files),
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build(app) {
          app.add(
            AssetSourceKind,
            memoryAssetSource("game.files", options.assets ?? sourceFiles()),
          );
          app.add(AssetKindKind, options.kind ?? bytesKind).add(ImporterKind, options.importer);
          for (const m of options.mappers ?? []) app.add(MaterialMapperKind, m);
        },
      }),
    ],
  });
  await app.start();
  const handles = refs.map((ref) => app.assets.load(ref));
  await app.assets.settled();
  app.step(0);
  const client = createInspectionClient(serveInspection(app));
  const infos = await Promise.all(refs.map((ref) => client.call("asset.info", { ref })));
  return { app, data: handles.map((h) => app.assets.get(h) as Uint8Array), infos };
}

test("a second App sharing the Host's files loads every Asset of a file from the Import Cache, without importing, byte for byte as imported", async () => {
  const files = memoryFiles();
  const { importer, runs } = counting();
  const first = await loadAll({ importer, files });
  expect(runs.count).toBe(1);
  expect(first.infos.every((i) => i.state === "ready" && i.cached === undefined)).toBe(true);
  expect([...files.files.keys()]).toEqual([
    expect.stringMatching(/^\.icicle\/cache\/imports\/[0-9a-f]{32}\.bin$/),
  ]);

  const second = await loadAll({ importer, files });
  expect(runs.count).toBe(1);
  expect(second.data).toEqual(first.data);
  expect(second.infos.map((i) => i.cached)).toEqual(refs.map(() => true));
  expect(second.infos.map(({ cached: _, ...i }) => i)).toEqual(first.infos);
});

const mapper: MaterialMapper = { id: "game.mapper", version: 1, extension: "", map: (m) => m };
const withFile = (o: LoadOptions, path: string, bytes: Uint8Array | string): LoadOptions => ({
  ...o,
  assets: { ...o.assets, [path]: bytes },
});

test.each<[string, (o: LoadOptions) => LoadOptions]>([
  ["the Importer's version", (o) => ({ ...o, importer: { ...o.importer, version: 2 } })],
  ["the Import Settings", (o) => withFile(o, "x.pack.import.toml", "scale = 2\n")],
  ["a Material Mapper's version", (o) => ({ ...o, mappers: [{ ...mapper, version: 2 }] })],
  [
    "the Baked Data version of a kind it produces",
    (o) => ({ ...o, kind: { ...bytesKind, bakedVersion: 1 } }),
  ],
  ["the source file", (o) => withFile(o, "x.pack", new Uint8Array([1, 2, 4]))],
  ["another file it read", (o) => withFile(o, "tex.bin", new Uint8Array([8]))],
])("a change of %s misses the Import Cache and imports afresh", async (_, change) => {
  const { importer, runs } = counting();
  const options: LoadOptions = {
    importer,
    files: memoryFiles(),
    assets: { ...sourceFiles(), "x.pack.import.toml": "scale = 1\n" },
    mappers: [mapper],
  };
  await loadAll(options);
  expect((await loadAll(options)).infos[0]?.cached).toBe(true);

  const { infos } = await loadAll(change(options));
  expect(runs.count).toBe(2);
  expect(infos.every((i) => i.state === "ready" && i.cached === undefined)).toBe(true);
});

const record = (files: ReturnType<typeof memoryFiles>) => {
  const [path, bytes] = [...files.files].find(([p]) => p.startsWith(".icicle/")) ?? [];
  return { path: path as string, bytes: bytes as Uint8Array };
};
const newlineAt = (bytes: Uint8Array) => bytes.indexOf(10);

test.each<[string, (bytes: Uint8Array) => Uint8Array]>([
  ["garbled", () => utf8("not a record")],
  ["cut short", (bytes) => bytes.subarray(0, bytes.length - 1)],
  ["cut inside its header", (bytes) => bytes.subarray(0, newlineAt(bytes) - 3)],
  [
    "of another format",
    (bytes) => {
      const text = new TextDecoder().decode(bytes.subarray(0, newlineAt(bytes)));
      const header = utf8(text.replace("icicle.importCache@1", "icicle.importCache@9"));
      return new Uint8Array([...header, ...bytes.subarray(newlineAt(bytes))]);
    },
  ],
])("a record %s misses the Import Cache and is written anew", async (_, spoil) => {
  const files = memoryFiles();
  const { importer, runs } = counting();
  const first = await loadAll({ importer, files });
  const { path, bytes } = record(files);
  files.files.set(path, spoil(bytes));

  const second = await loadAll({ importer, files });
  expect(runs.count).toBe(2);
  expect(second.data).toEqual(first.data);
  expect(record(files).bytes).toEqual(bytes);
  await loadAll({ importer, files });
  expect(runs.count).toBe(2);
});

test("a failed import writes no record, and loads again by importing", async () => {
  const files = memoryFiles();
  const { importer, runs } = counting();
  const failing = { ...importer, import: () => Promise.reject(new Error("bad pack")) };
  const failed = await loadAll({ importer: failing, files });
  expect(failed.infos[0]).toMatchObject({ state: "failed", error: "bad pack" });
  expect([...files.files.keys()]).toEqual([]);
  await loadAll({ importer, files });
  expect(runs.count).toBe(1);
});

test("a record that cannot be written leaves the load as it is and logs a warning", async () => {
  const files = { ...memoryFiles(), write: () => Promise.reject(new Error("disk full")) };
  const { importer } = counting();
  const { app, infos, data } = await loadAll({ importer, files });
  expect(infos.every((i) => i.state === "ready")).toBe(true);
  expect(data[0]).toEqual(new Uint8Array([1, 2, 3]));
  expect(app.log.read({ level: "warn" }).records).toEqual([
    expect.objectContaining({
      level: "warn",
      msg: 'The Import Cache record of "x.pack" could not be written: disk full',
    }),
  ]);
});

afterEach(() => void vi.unstubAllGlobals());

test.each<[string, () => Optional<HostFiles>]>([
  ["without the Host's files", () => undefined],
  [
    "without WebCrypto",
    () => {
      // As off a secure context: getRandomValues stays, subtle goes.
      vi.stubGlobal("crypto", { getRandomValues: crypto.getRandomValues.bind(crypto) });
      return memoryFiles();
    },
  ],
])("%s every load imports and nothing is cached", async (_, files) => {
  const { importer, runs } = counting();
  const host = files();
  for (const _ of [1, 2]) {
    const { infos } = await loadAll({ importer, ...(host && { files: host }) });
    expect(infos.every((i) => i.state === "ready" && i.cached === undefined)).toBe(true);
  }
  expect(runs.count).toBe(2);
  if (host) expect(await host.list("")).toEqual([]);
});

test("the Assets of one file loaded at once share one import", async () => {
  const { importer, runs } = counting();
  const { infos } = await loadAll({ importer });
  expect(infos.map((i) => i.state)).toEqual(refs.map(() => "ready"));
  expect(runs.count).toBe(1);
});

test("emitted chunks stay out of subAssets, cache in separate files, and read via AssetStore.readChunk without AssetEvents", async () => {
  const files = memoryFiles();
  const readLog: string[] = [];
  const trackedFiles: HostFiles = {
    read: async (p) => {
      readLog.push(p);
      return files.read(p);
    },
    write: (p, b) => files.write(p, b),
    list: (p) => files.list(p),
  };
  let runs = 0;
  const chunkImporter: Importer<{ scale: number }> = {
    id: "game.chunked",
    version: 1,
    extensions: [".pack"],
    produces: ["game.bytes"],
    settings: schema.object({ scale: schema.number() }),
    defaults: { scale: 1 },
    async import(ctx) {
      runs++;
      const raw = await ctx.read(ctx.path);
      ctx.emitChunk?.("mesh/0/page-1.bin", new Uint8Array([10, 20, 30]));
      ctx.emitChunk?.("mesh/0/page-2.bin", new Uint8Array([40, 50, 60]));
      return { "": raw, "mesh/0": raw.subarray(0, 2) };
    },
  };
  const { AssetEvent, AssetsResource, worldHash } = await import("./index.ts");
  const makeApp = () => {
    const plugin = definePlugin({
      name: "game",
      register: [
        AssetKindKind.define(bytesKind),
        ImporterKind.define(chunkImporter),
        AssetSourceKind.define(
          memoryAssetSource("game.mem", { "x.pack": new Uint8Array([1, 2, 3]) }),
        ),
      ],
    });
    const host: Host = {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      files: trackedFiles,
    };
    return createApp({ plugins: [plugin], host });
  };

  // Cold import caches main record and separate chunk files.
  const app1 = makeApp();
  await app1.start();
  const store1 = app1.world.resource(AssetsResource);
  if (!store1) throw new Error("AssetsResource missing");
  const h1 = store1.load("game.bytes:x.pack#mesh/0");
  await store1.settled();
  app1.step(0);
  expect(runs).toBe(1);
  expect(store1.info(h1).subAssets).toEqual(["mesh/0"]);
  const cachedPaths = [...files.files.keys()].sort();
  expect(cachedPaths.some((p) => p.includes(".chunks/"))).toBe(true);

  // Warm load from cache reads ONLY the main record, not the chunk files.
  readLog.length = 0;
  const app2 = makeApp();
  await app2.start();
  const store2 = app2.world.resource(AssetsResource);
  if (!store2) throw new Error("AssetsResource missing");
  const h2 = store2.load("game.bytes:x.pack#mesh/0");
  await store2.settled();
  app2.step(0);
  expect(runs).toBe(1);
  expect(store2.info(h2).cached).toBe(true);
  expect(readLog.some((p) => p.includes(".chunks/"))).toBe(false);

  // On-demand chunk read loads from separate file, emits zero AssetEvents, and leaves World Hash untouched.
  const hashBefore = worldHash(app2.world);
  const infoBefore = store2.info(h2);
  const chunk1 = await store2.readChunk(h2, "mesh/0/page-1.bin");
  expect(chunk1).toEqual(new Uint8Array([10, 20, 30]));
  expect(readLog.some((p) => p.includes(".chunks/"))).toBe(true);
  expect(store2.apply()).toEqual([]);
  expect(store2.info(h2)).toEqual(infoBefore);
  expect(worldHash(app2.world)).toEqual(hashBefore);
  expect(AssetEvent).toBeDefined();

  // Deleting a cached chunk file recovers cleanly by re-importing on demand.
  for (const key of [...files.files.keys()]) {
    if (key.includes(".chunks/")) files.files.delete(key);
  }
  const chunk2 = await store2.readChunk(h2, "mesh/0/page-2.bin");
  expect(chunk2).toEqual(new Uint8Array([40, 50, 60]));
  expect(runs).toBe(2);
  await app1.dispose();
  await app2.dispose();
});
