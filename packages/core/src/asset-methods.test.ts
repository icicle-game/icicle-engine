import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { type AssetKind, AssetKindKind, AssetSourceKind, memoryAssetSource } from "./asset.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient, type IcicleError } from "./protocol-client.ts";

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => {
    const s = new TextDecoder().decode(bytes);
    if (s === "bad") throw new Error("the text is bad");
    return s;
  },
};

async function connect(files: Record<string, string>) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(AssetKindKind, text)
        .add(AssetSourceKind, memoryAssetSource("game.files", files))
        .add(AssetSourceKind, memoryAssetSource("game.builtin", { "white.txt": "w" }, "@game/"));
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const fail = (method: string, params: object) =>
    client.call(method, params).catch((e: IcicleError) => e);
  return { app, client, fail };
}

test("rpc.discover describes the asset methods", async () => {
  const { client } = await connect({});
  const { methods } = await client.call("rpc.discover");
  expect(methods.filter((m) => m.name.startsWith("asset."))).toMatchInlineSnapshot(`
    [
      {
        "name": "asset.importers",
        "paramStructure": "by-name",
        "params": [],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "importers": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "defaults": {},
                    "extensions": {
                      "items": {
                        "type": "string",
                      },
                      "type": "array",
                    },
                    "id": {
                      "type": "string",
                    },
                    "produces": {
                      "items": {
                        "type": "string",
                      },
                      "type": "array",
                    },
                    "settings": {},
                    "version": {
                      "type": "integer",
                    },
                  },
                  "required": [
                    "id",
                    "version",
                    "extensions",
                    "produces",
                    "settings",
                    "defaults",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "importers",
            ],
            "type": "object",
          },
        },
        "summary": "Lists the Importers: the file endings each claims, the Asset Kinds it produces, and its Import Settings schema and defaults.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.info",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "ref",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "dependencies": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
              "error": {
                "type": "string",
              },
              "handle": {
                "type": "integer",
              },
              "importer": {
                "type": "string",
              },
              "ref": {
                "type": "string",
              },
              "settings": {},
              "state": {
                "enum": [
                  "loading",
                  "ready",
                  "failed",
                  "released",
                ],
              },
              "subAssets": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
              "warnings": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "ref",
              "handle",
              "state",
            ],
            "type": "object",
          },
        },
        "summary": "Describes a requested Asset: its Handle, its state, why it failed, and the import that made it.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.list",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "prefix",
            "required": false,
            "schema": {
              "type": "string",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "paths": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "paths",
            ],
            "type": "object",
          },
        },
        "summary": "Lists the Asset Paths of the source files under a prefix, sorted.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.reload",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "ref",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "handle": {
                "type": "integer",
              },
            },
            "required": [
              "handle",
            ],
            "type": "object",
          },
        },
        "summary": "Reads an Asset again; the new data replaces the old under the same Handle at the start of a Step.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.write",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "path",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "json",
            "required": false,
            "schema": {},
          },
          {
            "name": "base64",
            "required": false,
            "schema": {
              "type": "string",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "const": null,
          },
        },
        "summary": "Writes a source file, given as JSON or base64 bytes, through the Asset Source that mounts its path.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
    ]
  `);
});

test("asset.list gives the Asset Paths of the source files under a prefix, sorted", async () => {
  const { client } = await connect({
    "textures/b.png": "",
    "textures/a.png": "",
    "textures/a.png.import.json": "{}",
    "scenes/main.scene.json": "{}",
    // The source mounted at "@game/" shadows this one.
    "@game/hidden.txt": "",
  });
  expect(await client.call("asset.list", { prefix: "textures/" })).toEqual({
    paths: ["textures/a.png", "textures/a.png.import.json", "textures/b.png"],
  });
  expect((await client.call("asset.list", {})).paths).toEqual([
    "@game/white.txt",
    "scenes/main.scene.json",
    "textures/a.png",
    "textures/a.png.import.json",
    "textures/b.png",
  ]);
});

test("asset.info describes a requested Asset: its Handle, state and why it failed", async () => {
  const { app, client, fail } = await connect({ "a.txt": "hi", "b.txt": "bad" });
  app.assets.load("game.text:a.txt");
  app.assets.load("game.text:b.txt");
  expect(await client.call("asset.info", { ref: "game.text:./a.txt" })).toEqual({
    ref: "game.text:a.txt",
    handle: 1,
    state: "loading",
  });
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.info", { ref: "game.text:a.txt" })).toMatchObject({
    state: "ready",
  });
  expect(await client.call("asset.info", { ref: "game.text:b.txt" })).toEqual({
    ref: "game.text:b.txt",
    handle: 2,
    state: "failed",
    error: "the text is bad",
  });

  expect(await fail("asset.info", { ref: "game.text:c.txt" })).toMatchObject({
    kind: "icicle.unknown_name",
    candidates: ["game.text:a.txt", "game.text:b.txt"],
  });
  expect(await fail("asset.info", { ref: "game.text:../a.txt" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ref",
    message: 'Invalid params: "ref" is invalid: Asset Path "../a.txt" cannot contain "..".',
  });
});

test("asset.write changes a source file, and asset.reload brings the change in under the same Handle", async () => {
  const { app, client } = await connect({ "a.txt": "old" });
  const a = app.assets.load("game.text:a.txt");
  await app.assets.settled();
  app.step(0);

  expect(await client.call("asset.write", { path: "./a.txt", base64: btoa("new") })).toBeNull();
  expect(await client.call("asset.reload", { ref: "game.text:a.txt" })).toEqual({ handle: a });
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(a)).toBe("new");

  await client.call("asset.write", { path: "dir/b.txt", json: { n: 1 } });
  const b = app.assets.load("game.text:dir/b.txt");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(b)).toBe('{\n  "n": 1\n}\n');
  expect((await client.call("asset.list", { prefix: "dir/" })).paths).toEqual(["dir/b.txt"]);
});

test("asset.write fails on a bad path, bad content, or a path no writable Asset Source mounts", async () => {
  const readOnly = definePlugin({
    name: "game.ro",
    build: (app) =>
      void app.add(AssetSourceKind, {
        id: "game.ro",
        prefix: "ro/",
        read: async () => new Uint8Array(),
      }),
  });
  const app = createApp({ plugins: [InspectionPlugin, readOnly] });
  await app.start();
  const fail = (params: object) =>
    createInspectionClient(serveInspection(app))
      .call("asset.write", params as never)
      .catch((e: IcicleError) => e);
  const content = { json: null };
  expect(await fail({ path: "../a.txt", ...content })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "path",
  });
  expect(await fail({ path: "a.png#frame", ...content })).toMatchObject({ path: "path" });
  expect(await fail({ path: "a.txt" })).toMatchObject({ kind: "icicle.invalid_params" });
  expect(await fail({ path: "a.txt", json: 1, base64: "" })).toMatchObject({
    kind: "icicle.invalid_params",
  });
  expect(await fail({ path: "a.txt", base64: "not base64!" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "base64",
  });
  expect(await fail({ path: "ro/a.txt", ...content })).toMatchObject({
    kind: "icicle.forbidden",
    message: 'No writable Asset Source mounts "ro/a.txt".',
  });
});
