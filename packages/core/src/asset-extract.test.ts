import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  memoryAssetSource,
  parseAsset,
} from "./asset.ts";
import { type Importer, ImporterKind } from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { createInspectionClient, type IcicleError, type JsonObject } from "./protocol-client.ts";
import { schema } from "./schema.ts";
import { parseToml, tomlText } from "./toml.ts";

const utf8 = new TextEncoder();
const text = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

/** An authored kind: `.game.mat.toml` files, written as TOML. */
const mat: AssetKind<unknown> = {
  id: "game.mat",
  extensions: [".game.mat.toml"],
  decode: (bytes, ctx) => parseAsset(".game.mat.toml", ctx.path, bytes),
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

const project = `format = "icicle.project@2"
game = "icicle.script:src/main.ts"
assets = "assets"
code = "src"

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
  "materials/look.game.mat.toml": `# Refers to the model's Materials
base = "game.mat:models/hero.glb#material/Skin"   # kept comment
other = "game.mat:models/other.glb#material/Skin"
whole = "game.mesh:models/hero.glb#mesh/Body"
`,
};

async function connect(
  assets: Record<string, string> = heroFiles,
  files: AssetSource = memoryAssetSource("game.files", assets),
) {
  const host = memoryFiles({ "icicle.toml": project });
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
    to: "materials/skin.game.mat.toml",
  });
  const written = await read("materials/skin.game.mat.toml");
  const id = written.slice(6, 16);
  expect(written).toBe(`id = "${id}"\ncolor = [1, 0.5, 0]\nname = "Skin"\n`);
  expect(result).toEqual({
    path: "materials/skin.game.mat.toml",
    rewritten: ["icicle.toml", "materials/look.game.mat.toml"],
    settings: { materials: { Skin: `game.mat:${id}` } },
  });
  // Only the exact reference changes; the rest of the text stays as it was.
  expect(await read("materials/look.game.mat.toml")).toBe(`# Refers to the model's Materials
base = "game.mat:${id}"   # kept comment
other = "game.mat:models/other.glb#material/Skin"
whole = "game.mesh:models/hero.glb#mesh/Body"
`);
  expect(host.text("icicle.toml")).toContain(`skin = "game.mat:${id}"`);
  expect(parseToml(await read("models/hero.glb.import.toml"))).toEqual({
    materials: { Skin: `game.mat:${id}` },
  });

  // The remap written, the model's loaded Assets import again at the start of the next Step.
  await app.assets.settled();
  app.step(0);
  expect(text(app.assets.get(body) as Uint8Array)).toBe(`game.mat:${id}`);
  expect(app.assets.info(body)).toMatchObject({
    settings: { materials: { Skin: `game.mat:${id}` } },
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
    "models/hero.glb.import.toml": '[materials]\nEye = "game.mat:eye.game.mat.toml"\n',
  });
  const { settings } = await client.call("asset.extract", {
    ref: "game.mat:models/hero.glb#material/Skin",
    to: "skin.game.mat.toml",
  });
  const id = (await read("skin.game.mat.toml")).slice(6, 16);
  const both = {
    materials: { Eye: "game.mat:eye.game.mat.toml", Skin: `game.mat:${id}` },
  };
  expect(settings).toEqual(both);
  expect(parseToml(await read("models/hero.glb.import.toml"))).toEqual(both);
});

test("asset.extract rejects a ref that is no imported Asset with an authored format, or a `to` that exists or is not of its kind, changing no file", async () => {
  const { fail, snapshot } = await connect({ ...heroFiles, "taken.game.mat.toml": "" });
  const before = await snapshot();
  const cases: [JsonObject, string, kind?: string][] = [
    [
      { ref: "game.mat:models/hero.glb#material/Skin", to: "taken.game.mat.toml" },
      "to",
      "icicle.conflict",
    ],
    [{ ref: "game.mat:models/hero.glb#material/Skin", to: "skin.toml" }, "to"],
    [{ ref: "game.mat:materials/look.game.mat.toml", to: "copy.game.mat.toml" }, "ref"],
    [{ ref: "game.mesh:models/hero.glb#mesh/Body", to: "body.game.mat.toml" }, "ref"],
    [
      { ref: "game.mat:models/hero.glb#material/Nope", to: "nope.game.mat.toml" },
      "ref",
      "icicle.unknown_name",
    ],
    [{ ref: "game.mat:models/none.glb#material/Skin", to: "none.game.mat.toml" }, "ref"],
    [{ ref: "game.nope:models/hero.glb#material/Skin", to: "nope.game.mat.toml" }, "ref"],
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
      path === "materials/look.game.mat.toml"
        ? Promise.reject(new Error("disk full"))
        : write(path, bytes),
  });
  expect(
    await fail({ ref: "game.mat:models/hero.glb#material/Skin", to: "skin.game.mat.toml" }),
  ).toMatchObject({
    kind: "icicle.bad_state",
    message: expect.stringMatching(/part way: disk full/),
    details: { done: [{ write: "skin.game.mat.toml" }, { write: "icicle.toml" }] },
  });
});

test("asset.extract fails, writing nothing, when it cannot tell whether `to` exists", async () => {
  const files = memoryAssetSource("game.files", heroFiles);
  const read = files.read.bind(files);
  const { fail, snapshot } = await connect(heroFiles, {
    ...files,
    read: (path) =>
      path === "skin.game.mat.toml" ? Promise.reject(new Error("EACCES")) : read(path),
  });
  const before = await snapshot();
  expect(
    await fail({ ref: "game.mat:models/hero.glb#material/Skin", to: "skin.game.mat.toml" }),
  ).toMatchObject({ message: expect.stringMatching(/EACCES/) });
  expect(await snapshot()).toEqual(before);
});
