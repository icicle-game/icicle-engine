import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import {
  authorAssetBytes,
  type BrokenAssetRef,
  brokenAssetRefs,
  configureAsset,
  deleteAsset,
  extractAsset,
  gameCodeMentions,
  moveAsset,
  readAssetDocument,
} from "./asset-authoring.ts";
import { ComponentKind, defineComponent } from "./component.ts";
import { type Importer, ImporterKind, importSettingsSuffix } from "./importer.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { schema } from "./schema.ts";
import { tomlText } from "./toml.ts";

const utf8 = (text: string) => new TextEncoder().encode(text);
const textOf = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

const Label = defineComponent("game.Label", { text: asset("game.text") });

const textKind: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => textOf(bytes),
};

const matKind: AssetKind<string> = {
  id: "game.mat",
  extensions: [".game.mat.toml"],
  decode: (bytes) => textOf(bytes),
  author: (json) => utf8(tomlText(json as never)),
};

const modelImporter: Importer<{ scale: number; mat?: Optional<string> }> = {
  id: "game.model",
  version: 1,
  extensions: [".vrm"],
  produces: ["game.text", "game.mat"],
  kindOf: (name) => (name.startsWith("material/") ? "game.mat" : "game.text"),
  settings: schema.object({
    scale: schema.number(),
    mat: schema.optional(schema.string()),
  }),
  defaults: { scale: 1 },
  remap: (name, to) => (name === "material/Skin" ? { mat: to } : undefined),
  async import(ctx) {
    const bytes = await ctx.read(ctx.path);
    return {
      "": bytes,
      "mesh/Body": bytes,
      "material/Skin": utf8('{ "color": "red" }'),
    };
  },
};

function memoryFiles(files: Record<string, string>): HostFiles & { text(path: string): string } {
  const held = new Map(Object.entries(files));
  return {
    read: async (path) => {
      const file = held.get(path);
      if (file === undefined)
        throw Object.assign(new Error(`No file "${path}".`), { name: "NotFoundError" });
      return utf8(file);
    },
    write: async (path, bytes) => void held.set(path, textOf(bytes)),
    list: async (dir) => {
      const prefix = dir === "" ? "" : `${dir}/`;
      return [...held.keys()]
        .filter((p) => p.startsWith(prefix))
        .map((p) => p.slice(prefix.length))
        .sort();
    },
    text: (path) => held.get(path) as string,
  };
}

/** Builds an App with NO InspectionPlugin to verify Layer-1 authoring operations work directly. */
async function plainApp(
  assets: Record<string, string>,
  projectFiles: Record<string, string> = {
    "icicle.toml":
      'format = "icicle.project@2"\ngame = "icicle.script:gaama1aaaa"\nassets = "assets"\ncode = "src"\n',
    "src/game.ts": 'export const hero = "models/hero.vrm";\n',
    "src/node_modules/pkg/index.ts": 'export const ignored = "models/hero.vrm";\n',
    "src/.hidden/skip.ts": 'export const skipped = "models/hero.vrm";\n',
    "src/dist/out.js": 'export const built = "models/hero.vrm";\n',
  },
) {
  const source = memoryAssetSource("game.files", assets);
  const hostFiles = memoryFiles(projectFiles);
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(ComponentKind, Label)
        .add(AssetKindKind, textKind)
        .add(AssetKindKind, matKind)
        .add(ImporterKind, modelImporter)
        .add(AssetSourceKind, source);
    },
  });
  const app = createApp({
    plugins: [game],
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files: hostFiles },
  });
  await app.start();
  return { app, source, hostFiles };
}

test("brokenAssetRefs finds missing files, missing sub-assets and unknown kinds without InspectionPlugin", async () => {
  const { app } = await plainApp({
    "src/game.ts": "",
    "src/game.ts.uid": 'id = "gaama1aaaa"\n',
    "models/hero.vrm": "hero",
    "scenes/a.game.mat.toml": [
      'ok = "game.text:models/hero.vrm#mesh/Body"',
      'missing = "game.text:models/gone.vrm"',
      'badPart = "game.text:models/hero.vrm#mesh/Nope"',
      'badKind = "game.nope:models/hero.vrm"',
      "",
    ].join("\n"),
    "x/m.game.mat.toml": 'tex = "game.text:x/missing.txt"\n',
  });
  const broken = (b: BrokenAssetRef) => `${b.file} ${b.ref} ${b.reason}`;
  expect((await brokenAssetRefs(app)).map(broken)).toEqual([
    "scenes/a.game.mat.toml game.text:models/hero.vrm#mesh/Body path_ref",
    "scenes/a.game.mat.toml game.text:models/gone.vrm missing_file",
    "scenes/a.game.mat.toml game.text:models/hero.vrm#mesh/Nope missing_asset",
    "scenes/a.game.mat.toml game.nope:models/hero.vrm unknown_kind",
    "x/m.game.mat.toml game.text:x/missing.txt missing_file",
  ]);
  expect((await brokenAssetRefs(app, "x/")).map(broken)).toEqual([
    "x/m.game.mat.toml game.text:x/missing.txt missing_file",
  ]);
  await app.dispose();
});

test("authorAssetBytes emits canonical Asset Kind bytes, schema-typed Import Settings TOML, plain TOML for another .toml file, and JSON otherwise", async () => {
  const { app } = await plainApp({});
  expect(textOf(authorAssetBytes(app.registry, "m.game.mat.toml", { color: "blue" }))).toBe(
    'color = "blue"\n',
  );
  expect(
    textOf(authorAssetBytes(app.registry, `hero.vrm${importSettingsSuffix}`, { scale: 2 })),
  ).toBe("scale = 2.0\n");
  expect(textOf(authorAssetBytes(app.registry, "notes.txt", { a: 1 }))).toBe('{\n  "a": 1\n}\n');
  for (const path of [`notes.txt${importSettingsSuffix}`, "notes.toml"]) {
    expect(textOf(authorAssetBytes(app.registry, path, { b: 1, a: [2] }))).toBe("b = 1\na = [2]\n");
  }
  await app.dispose();
});

test("readAssetDocument, configureAsset, moveAsset, deleteAsset and extractAsset work directly without InspectionPlugin", async () => {
  const { app, source } = await plainApp({
    "models/hero.vrm": "hero",
    "materials/m.game.mat.toml": 'ref = "game.mat:models/hero.vrm#material/Skin"\n',
    "notes.json": '{"ok":true}',
  });

  expect(await readAssetDocument(app, "materials/m.game.mat.toml")).toEqual({
    ref: "game.mat:models/hero.vrm#material/Skin",
  });
  expect(await readAssetDocument(app, "notes.json")).toEqual({ ok: true });

  // Concurrent configureAsset calls serialize so neither overwrites the other.
  const [c1, c2] = await Promise.all([
    configureAsset(app, "models/hero.vrm", { scale: 3 }),
    configureAsset(app, "models/hero.vrm", { mat: "game.mat:materials/m.game.mat.toml" }),
  ]);
  expect(c1.settings).toEqual({ scale: 3 });
  expect(c2.settings).toEqual({ scale: 3, mat: "game.mat:materials/m.game.mat.toml" });

  const extracted = await extractAsset(
    app,
    "game.mat:models/hero.vrm#material/Skin",
    "materials/skin.game.mat.toml",
  );
  const skin = textOf(await source.read("materials/skin.game.mat.toml"));
  expect(skin).toMatch(/^id = "\w{10}"\ncolor = "red"\n$/);
  const skinRef = `game.mat:${skin.slice(6, 16)}`;
  expect(extracted).toEqual({
    path: "materials/skin.game.mat.toml",
    rewritten: ["materials/m.game.mat.toml"],
    settings: { scale: 3, mat: skinRef },
  });

  const moved = await moveAsset(app, "models/hero.vrm", "chars/hero.vrm");
  expect(moved.moved).toEqual([
    { from: "models/hero.vrm", to: "chars/hero.vrm" },
    { from: `models/hero.vrm${importSettingsSuffix}`, to: `chars/hero.vrm${importSettingsSuffix}` },
  ]);
  expect(moved.mentions).toEqual([{ file: "src/game.ts", line: 1 }]);

  const dry = await deleteAsset(app, "materials/skin.game.mat.toml", { dryRun: true });
  expect(dry.deleted).toEqual(["materials/skin.game.mat.toml"]);
  expect(dry.broken).toContainEqual({
    file: "materials/m.game.mat.toml",
    ref: skinRef,
  });
  await deleteAsset(app, "materials/skin.game.mat.toml");
  await expect(source.read("materials/skin.game.mat.toml")).rejects.toMatchObject({
    name: "NotFoundError",
  });

  await app.dispose();
});

test("gameCodeMentions scans Game code lines matching a predicate and skips dot dirs, node_modules and dist", async () => {
  const { app, hostFiles } = await plainApp({});
  const found = await gameCodeMentions(hostFiles, (line) => line.includes("models/hero.vrm"));
  expect(found).toEqual([
    { file: "src/game.ts", line: 1, text: 'export const hero = "models/hero.vrm";' },
  ]);
  await app.dispose();
});
