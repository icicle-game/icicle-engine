import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  memoryAssetSource,
} from "./asset.ts";
import { type Importer, ImporterKind } from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { createInspectionClient, type IcicleError, type JsonObject } from "./protocol-client.ts";
import { schema } from "./schema.ts";
import { parseDocument, tomlText } from "./toml.ts";

const utf8 = new TextEncoder();
const text = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

/** An authored kind: `.imaterial` files, written as TOML. */
const mat: AssetKind<unknown> = {
  id: "game.mat",
  extensions: [".imaterial"],
  decode: (bytes) => parseDocument(text(bytes)),
  author: (json) => utf8.encode(tomlText(json as JsonObject)),
};
/** A kind with no authored file format. */
const mesh: AssetKind<unknown> = { id: "game.mesh", decode: (bytes) => bytes };

/** A `.glb` makes `material/Skin` and `mesh/Body`; its `materials` setting remaps Materials. */
const model: Importer<{ materials?: Optional<Record<string, string>> }> = {
  id: "game.model",
  version: 1,
  extensions: [".glb"],
  produces: ["game.mat", "game.mesh"],
  kindOf: (name) => (name.startsWith("material/") ? "game.mat" : "game.mesh"),
  settings: schema.object({
    materials: schema.optional(schema.raw<Record<string, string>>({ type: "object" })),
  }),
  defaults: {},
  remap: (name, ref) =>
    name.startsWith("material/") ? { materials: { [name.slice(9)]: ref } } : undefined,
  async import(ctx) {
    await ctx.read(ctx.path);
    const body = ctx.settings.materials?.Skin ?? `game.mat:${ctx.path}#material/Skin`;
    return {
      "material/Skin": utf8.encode('{ "color": [1, 0.5, 0], "name": "Skin" }'),
      "mesh/Body": utf8.encode(body),
    };
  },
};

const project = `format = "icicle.project@1"
game = "src/main.ts"
assets = "assets"

[settings]
skin = "game.mat:models/hero.glb#material/Skin"
`;

function memoryFiles(files: Record<string, string>): HostFiles & { text(path: string): string } {
  const held = new Map(Object.entries(files));
  return {
    read: async (path) => {
      const file = held.get(path);
      if (file === undefined)
        throw Object.assign(new Error(`No file "${path}".`), { name: "NotFoundError" });
      return utf8.encode(file);
    },
    write: async (path, bytes) => void held.set(path, text(bytes)),
    list: async () => [],
    text: (path) => held.get(path) as string,
  };
}

const heroFiles = {
  "models/hero.glb": "hero",
  "models/other.glb": "other",
  "materials/look.imaterial": `# Refers to the model's Materials
base = "game.mat:models/hero.glb#material/Skin"   # kept comment
other = "game.mat:models/other.glb#material/Skin"
whole = "game.mesh:models/hero.glb#mesh/Body"
`,
};

async function connect(
  assets: Record<string, string> = heroFiles,
  files: AssetSource = memoryAssetSource("game.files", assets),
) {
  const host = memoryFiles({ "project.iproject": project });
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(AssetKindKind, mat)
        .add(AssetKindKind, mesh)
        .add(ImporterKind, model)
        .add(AssetSourceKind, files);
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, game],
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files: host },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const fail = (params: object) =>
    client.call("asset.extract", params as never).catch((e: IcicleError) => e);
  const read = async (path: string) => text(await files.read(path));
  const snapshot = async () =>
    Object.fromEntries(
      await Promise.all(((await files.list?.()) ?? []).sort().map(async (p) => [p, await read(p)])),
    );
  return { app, client, fail, read, host, snapshot };
}

test("extracting an imported Material writes it as its authored file, remaps the model to it and rewrites the references to it, and the model's loaded Assets reload with no asset.reload", async () => {
  const { app, client, read, host } = await connect();
  const skin = app.assets.load("game.mat:models/hero.glb#material/Skin");
  const body = app.assets.load("game.mesh:models/hero.glb#mesh/Body");
  await app.assets.settled();
  app.step(0);
  expect(text(app.assets.get(body) as Uint8Array)).toBe("game.mat:models/hero.glb#material/Skin");
  const { cursor } = await client.call("asset.changes", {});

  const result = await client.call("asset.extract", {
    ref: "game.mat:models/hero.glb#material/Skin",
    to: "materials/skin.imaterial",
  });
  expect(result).toEqual({
    path: "materials/skin.imaterial",
    rewritten: ["materials/look.imaterial", "project.iproject"],
    settings: { materials: { Skin: "game.mat:materials/skin.imaterial" } },
  });
  expect(await read("materials/skin.imaterial")).toBe('color = [1, 0.5, 0]\nname = "Skin"\n');
  // Only the exact reference changes; the rest of the text stays as it was.
  expect(await read("materials/look.imaterial")).toBe(`# Refers to the model's Materials
base = "game.mat:materials/skin.imaterial"   # kept comment
other = "game.mat:models/other.glb#material/Skin"
whole = "game.mesh:models/hero.glb#mesh/Body"
`);
  expect(host.text("project.iproject")).toContain('skin = "game.mat:materials/skin.imaterial"');
  expect(parseDocument(await read("models/hero.glb.iimport"))).toEqual({
    materials: { Skin: "game.mat:materials/skin.imaterial" },
  });

  // The remap written, the model's loaded Assets import again at the start of the next Step.
  await app.assets.settled();
  app.step(0);
  expect(text(app.assets.get(body) as Uint8Array)).toBe("game.mat:materials/skin.imaterial");
  expect(app.assets.info(body)).toMatchObject({
    settings: { materials: { Skin: "game.mat:materials/skin.imaterial" } },
  });
  const { events } = await client.call("asset.changes", { since: cursor });
  expect(events.map((e) => `${e.event} ${e.ref}`)).toEqual([
    "reloaded game.mat:models/hero.glb#material/Skin",
    "reloaded game.mesh:models/hero.glb#mesh/Body",
  ]);
  expect(app.assets.info(skin)).toMatchObject({ state: "ready" });
});

test("extracting a Material keeps the model's other remaps", async () => {
  const { client, read } = await connect({
    ...heroFiles,
    "models/hero.glb.iimport": '[materials]\nEye = "game.mat:eye.imaterial"\n',
  });
  const { settings } = await client.call("asset.extract", {
    ref: "game.mat:models/hero.glb#material/Skin",
    to: "skin.imaterial",
  });
  const both = { materials: { Eye: "game.mat:eye.imaterial", Skin: "game.mat:skin.imaterial" } };
  expect(settings).toEqual(both);
  expect(parseDocument(await read("models/hero.glb.iimport"))).toEqual(both);
});

test("asset.extract rejects a ref that is no imported Asset with an authored format, or a `to` that exists or is not of its kind, changing no file", async () => {
  const { fail, snapshot } = await connect({ ...heroFiles, "taken.imaterial": "" });
  const before = await snapshot();
  const cases: [JsonObject, string, kind?: string][] = [
    [
      { ref: "game.mat:models/hero.glb#material/Skin", to: "taken.imaterial" },
      "to",
      "icicle.conflict",
    ],
    [{ ref: "game.mat:models/hero.glb#material/Skin", to: "skin.toml" }, "to"],
    [{ ref: "game.mat:materials/look.imaterial", to: "copy.imaterial" }, "ref"],
    [{ ref: "game.mesh:models/hero.glb#mesh/Body", to: "body.imaterial" }, "ref"],
    [
      { ref: "game.mat:models/hero.glb#material/Nope", to: "nope.imaterial" },
      "ref",
      "icicle.unknown_name",
    ],
    [{ ref: "game.mat:models/none.glb#material/Skin", to: "none.imaterial" }, "ref"],
    [{ ref: "game.nope:models/hero.glb#material/Skin", to: "nope.imaterial" }, "ref"],
  ];
  for (const [params, path, kind = "icicle.invalid_params"] of cases) {
    expect(await fail(params), JSON.stringify(params)).toMatchObject({
      kind,
      path,
    });
  }
  expect(await snapshot()).toEqual(before);
});

test("asset.extract that fails part way lists the files it wrote", async () => {
  const files = memoryAssetSource("game.files", heroFiles);
  const write = files.write?.bind(files) as NonNullable<AssetSource["write"]>;
  const { fail } = await connect(heroFiles, {
    ...files,
    write: (path, bytes) =>
      path === "materials/look.imaterial"
        ? Promise.reject(new Error("disk full"))
        : write(path, bytes),
  });
  expect(
    await fail({ ref: "game.mat:models/hero.glb#material/Skin", to: "skin.imaterial" }),
  ).toMatchObject({
    kind: "icicle.bad_state",
    message: expect.stringMatching(/part way: disk full/),
    details: { done: [{ write: "skin.imaterial" }, { write: "project.iproject" }] },
  });
});

test("asset.extract fails, writing nothing, when it cannot tell whether `to` exists", async () => {
  const files = memoryAssetSource("game.files", heroFiles);
  const read = files.read.bind(files);
  const { fail, snapshot } = await connect(heroFiles, {
    ...files,
    read: (path) => (path === "skin.imaterial" ? Promise.reject(new Error("EACCES")) : read(path)),
  });
  const before = await snapshot();
  expect(
    await fail({ ref: "game.mat:models/hero.glb#material/Skin", to: "skin.imaterial" }),
  ).toMatchObject({ message: expect.stringMatching(/EACCES/) });
  expect(await snapshot()).toEqual(before);
});
