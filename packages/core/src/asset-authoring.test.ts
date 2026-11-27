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
  brokenAssetRefs,
  configureAsset,
  deleteAsset,
  documentRefs,
  extractAsset,
  gameCodeMentions,
  moveAsset,
  readAssetDocument,
  rewriteRefs,
} from "./asset-authoring.ts";
import { ComponentKind, defineComponent } from "./component.ts";
import { type Importer, ImporterKind, importSettingsSuffix } from "./importer.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { schema } from "./schema.ts";
import { tomlText } from "./toml.ts";

const utf8 = (text: string) => new TextEncoder().encode(text);
const textOf = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

const sampleScene = `# The hero's scene
format = "icicle.scene@1"

[[entities]]
id = "hero"
components."icicle.MeshRenderer" = { mesh = "icicle.mesh:models/hero.vrm#mesh/Body",   material = '' }

[[entities]]
id = "ground"   # stays
components."game.Look" = { skin = 'icicle.texture:models/hero.vrm', other = "icicle.texture:models/hero.vrm.png" }
`;

test("documentRefs lists each reference string in a TOML or JSON document's values once, skipping empty and anonymous ones", () => {
  expect(documentRefs(sampleScene)).toEqual([
    "icicle.mesh:models/hero.vrm#mesh/Body",
    "icicle.texture:models/hero.vrm",
    "icicle.texture:models/hero.vrm.png",
  ]);
  expect(
    documentRefs(
      '{ "a": ["game.text:a.txt", "game.text:#inline/1", "not a ref: x", "game.text:a.txt"] }',
    ),
  ).toEqual(["game.text:a.txt"]);
});

test("rewriteRefs replaces the moved file's references in the text itself, keeping every other byte", () => {
  const moved = (file: string) => (file === "models/hero.vrm" ? "chars/hero.vrm" : undefined);
  expect(rewriteRefs(sampleScene, moved)).toBe(
    sampleScene
      .replace('"icicle.mesh:models/hero.vrm#mesh/Body"', '"icicle.mesh:chars/hero.vrm#mesh/Body"')
      .replace("'icicle.texture:models/hero.vrm'", "'icicle.texture:chars/hero.vrm'"),
  );
  expect(rewriteRefs(sampleScene, () => undefined)).toBeUndefined();
});

test("rewriteRefs writes a reference to a moved file in its canonical form", () => {
  expect(
    rewriteRefs('a = "game.text:./x//a.txt"\n', (f) => (f === "x/a.txt" ? "y.txt" : undefined)),
  ).toBe('a = "game.text:y.txt"\n');
});

test("rewriteRefs fails when replacing the text would change more than the references", () => {
  const text = 'a = "game.text:a.txt"\nb = """\nsee "game.text:a.txt"\n"""\n';
  expect(() => rewriteRefs(text, () => "b.txt")).toThrow(
    "replacing its references would change other values",
  );
});

const Label = defineComponent("game.Label", { text: asset("game.text") });

const textKind: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => textOf(bytes),
};

const matKind: AssetKind<string> = {
  id: "game.mat",
  extensions: [".imaterial"],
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
      "material/Skin": utf8('color = "red"\n'),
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
    "project.iproject": 'format = "icicle.project@2"\ngame = "src/game.ts"\nassets = "assets"\n',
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
    "models/hero.vrm": "hero",
    "scenes/a.imaterial": [
      'ok = "game.text:models/hero.vrm#mesh/Body"',
      'missing = "game.text:models/gone.vrm"',
      'badPart = "game.text:models/hero.vrm#mesh/Nope"',
      'badKind = "game.nope:models/hero.vrm"',
      "",
    ].join("\n"),
    "x/m.imaterial": 'tex = "game.text:x/missing.txt"\n',
  });
  expect(await brokenAssetRefs(app)).toEqual([
    { file: "scenes/a.imaterial", ref: "game.text:models/gone.vrm", reason: "missing_file" },
    {
      file: "scenes/a.imaterial",
      ref: "game.text:models/hero.vrm#mesh/Nope",
      reason: "missing_asset",
    },
    { file: "scenes/a.imaterial", ref: "game.nope:models/hero.vrm", reason: "unknown_kind" },
    { file: "x/m.imaterial", ref: "game.text:x/missing.txt", reason: "missing_file" },
  ]);
  expect(await brokenAssetRefs(app, "x/")).toEqual([
    { file: "x/m.imaterial", ref: "game.text:x/missing.txt", reason: "missing_file" },
  ]);
  await app.dispose();
});

test("authorAssetBytes emits canonical Asset Kind bytes, schema-typed Import Settings TOML, JSON by default, or TOML fallback", async () => {
  const { app } = await plainApp({});
  expect(textOf(authorAssetBytes(app.registry, "m.imaterial", { color: "blue" }))).toBe(
    'color = "blue"\n',
  );
  expect(
    textOf(authorAssetBytes(app.registry, `hero.vrm${importSettingsSuffix}`, { scale: 2 })),
  ).toBe("scale = 2.0\n");
  expect(textOf(authorAssetBytes(app.registry, "notes.txt", { a: 1 }))).toBe('{\n  "a": 1\n}\n');
  expect(
    textOf(
      authorAssetBytes(
        app.registry,
        `notes.txt${importSettingsSuffix}`,
        { b: 1, a: [2] },
        {
          fallback: "toml",
        },
      ),
    ),
  ).toBe("b = 1\na = [2]\n");
  await app.dispose();
});

test("readAssetDocument, configureAsset, moveAsset, deleteAsset and extractAsset work directly without InspectionPlugin", async () => {
  const { app, source } = await plainApp({
    "models/hero.vrm": "hero",
    "materials/m.imaterial": 'ref = "game.mat:models/hero.vrm#material/Skin"\n',
    "notes.json": '{"ok":true}',
  });

  expect(await readAssetDocument(app, "materials/m.imaterial")).toEqual({
    ref: "game.mat:models/hero.vrm#material/Skin",
  });
  expect(await readAssetDocument(app, "notes.json")).toEqual({ ok: true });

  // Concurrent configureAsset calls serialize so neither overwrites the other.
  const [c1, c2] = await Promise.all([
    configureAsset(app, "models/hero.vrm", { scale: 3 }),
    configureAsset(app, "models/hero.vrm", { mat: "game.mat:materials/m.imaterial" }),
  ]);
  expect(c1.settings).toEqual({ scale: 3 });
  expect(c2.settings).toEqual({ scale: 3, mat: "game.mat:materials/m.imaterial" });

  const extracted = await extractAsset(
    app,
    "game.mat:models/hero.vrm#material/Skin",
    "materials/skin.imaterial",
  );
  expect(extracted).toEqual({
    path: "materials/skin.imaterial",
    rewritten: ["materials/m.imaterial"],
    settings: { scale: 3, mat: "game.mat:materials/skin.imaterial" },
  });
  expect(textOf(await source.read("materials/skin.imaterial"))).toBe('color = "red"\n');

  const moved = await moveAsset(app, "models/hero.vrm", "chars/hero.vrm");
  expect(moved.moved).toEqual([
    { from: "models/hero.vrm", to: "chars/hero.vrm" },
    { from: `models/hero.vrm${importSettingsSuffix}`, to: `chars/hero.vrm${importSettingsSuffix}` },
  ]);
  expect(moved.mentions).toEqual([{ file: "src/game.ts", line: 1 }]);

  const dry = await deleteAsset(app, "materials/skin.imaterial", { dryRun: true });
  expect(dry.deleted).toEqual(["materials/skin.imaterial"]);
  expect(dry.broken).toContainEqual({
    file: "materials/m.imaterial",
    ref: "game.mat:materials/skin.imaterial",
  });
  await deleteAsset(app, "materials/skin.imaterial");
  await expect(source.read("materials/skin.imaterial")).rejects.toMatchObject({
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
