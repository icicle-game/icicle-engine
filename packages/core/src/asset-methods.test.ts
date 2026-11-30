import { expect, test, vi } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import { ComponentKind, defineComponent } from "./component.ts";
import { importSettingsSuffix } from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import {
  createInspectionClient,
  type IcicleError,
  type JsonObject,
  type JsonValue,
} from "./protocol-client.ts";
import { SceneId } from "./scene-id.ts";
import { parseToml, tomlText } from "./toml.ts";

const Label = defineComponent("game.Label", { text: asset("game.text") });
const Skin = defineComponent("game.Skin", { surface: asset("game.surface") });

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => {
    const s = new TextDecoder().decode(bytes);
    if (s === "bad") throw new Error("the text is bad");
    return s;
  },
};

/** An authored kind of `.game.surface.toml` files; one whose `rough` is a string does not decode. */
const mat: AssetKind<string> = {
  id: "game.surface",
  extensions: [".game.surface.toml"],
  look: { label: "Surface", icon: "material", hue: "material" },
  decode(bytes, ctx) {
    const s = new TextDecoder().decode(bytes);
    const json = parseToml(s);
    if (typeof json.rough === "string") {
      throw Object.assign(new Error("rough: must be a number"), {
        issues: [{ path: "rough", message: "must be a number" }],
      });
    }
    if (typeof json.base === "string") ctx.load(json.base);
    return s;
  },
  author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
};

/** Lists, a line each, the references of the Assets it loads with it; its `.game.list.toml` files are not written by it. */
const list: AssetKind<string[]> = {
  id: "game.list",
  extensions: [".game.list.toml"],
  decode(bytes, ctx) {
    const refs = new TextDecoder().decode(bytes).split("\n");
    for (const ref of refs) ctx.load(ref);
    return refs;
  },
};

async function connect(
  files: Record<string, string>,
  source: AssetSource = memoryAssetSource("game.files", files),
) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(ComponentKind, Label)
        .add(ComponentKind, Skin)
        .add(AssetKindKind, text)
        .add(AssetKindKind, list)
        .add(AssetKindKind, mat)
        .add(AssetSourceKind, source)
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
        "name": "asset.assign_ids",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "paths",
            "required": false,
            "schema": {
              "items": {
                "type": "string",
              },
              "type": "array",
            },
          },
          {
            "name": "dryRun",
            "required": false,
            "schema": {
              "type": "boolean",
            },
          },
          {
            "name": "fix",
            "required": false,
            "schema": {
              "type": "boolean",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "assigned": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "copyOf": {
                      "type": "string",
                    },
                    "id": {
                      "type": "string",
                    },
                    "path": {
                      "type": "string",
                    },
                    "restored": {
                      "const": true,
                    },
                  },
                  "required": [
                    "path",
                    "id",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "problems": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "path": {
                      "type": "string",
                    },
                    "problem": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "path",
                    "problem",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "rewritten": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "assigned",
              "problems",
              "rewritten",
            ],
            "type": "object",
          },
        },
        "summary": "Gives each file an Asset Kind or Importer claims an Asset Id when it has none, at the start of an authored file or of a source file's Import Settings, or in a \`.uid\` file beside code, and each copy of a file one of its own, then rewrites in place the references by path in authored Assets, Import Settings and the Project Manifest as ones by id. With paths, only gives those files ids; with dryRun, only lists; with fix, of files that came with one id the one with the shortest path keeps it. Lists the files it gave ids, those whose ids it could not settle and why, and the files it rewrote.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.broken_refs",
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
              "broken": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "candidates": {
                      "items": {
                        "type": "string",
                      },
                      "type": "array",
                    },
                    "file": {
                      "type": "string",
                    },
                    "fix": {
                      "type": "string",
                    },
                    "line": {
                      "type": "integer",
                    },
                    "path": {
                      "type": "string",
                    },
                    "reason": {
                      "enum": [
                        "unknown_kind",
                        "unknown_id",
                        "duplicate_id",
                        "path_ref",
                        "missing_file",
                        "missing_asset",
                        "wrong_kind",
                      ],
                    },
                    "ref": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "file",
                    "ref",
                    "reason",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "broken",
            ],
            "type": "object",
          },
        },
        "summary": "Lists the references, in authored Assets, Import Settings, the Project Manifest and by id in the Game's code (only files under a prefix if given), that name an Asset Kind none registered, an Asset Id no file or several have, a file by path that takes an id (with the reference to write instead), a file that is missing, an Asset its file does not make, or one of another kind; and the files with an id another has too.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.changes",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "since",
            "required": false,
            "schema": {
              "type": "integer",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "cursor": {
                "type": "integer",
              },
              "events": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "error": {
                      "type": "string",
                    },
                    "event": {
                      "enum": [
                        "loaded",
                        "failed",
                        "reloaded",
                        "released",
                        "renamed",
                      ],
                    },
                    "from": {
                      "type": "string",
                    },
                    "generation": {
                      "type": "integer",
                    },
                    "handle": {
                      "type": "integer",
                    },
                    "ref": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "ref",
                    "handle",
                    "generation",
                    "event",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "events",
              "cursor",
            ],
            "type": "object",
          },
        },
        "summary": "Reads, from a cursor, each load or release that took effect: the Asset, the generation of the request, and whether it loaded, failed, reloaded or was released; and each rename of one by path, when its file got an Asset Id or moved without one, with the reference it had before.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.configure",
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
            "name": "patch",
            "required": true,
            "schema": {
              "type": "object",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "reloaded": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "generation": {
                      "type": "integer",
                    },
                    "ref": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "ref",
                    "generation",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "settings": {},
            },
            "required": [
              "settings",
              "reloaded",
            ],
            "type": "object",
          },
        },
        "summary": "Changes a source file's Import Settings by a JSON Merge Patch of those in effect and writes them to its .import.toml; an object patches an array item by item, keyed by index. Calls apply one at a time, each over what the one before wrote. The file's requested Assets reload with them, taking effect at the start of a Step; it lists the reloads it queued.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.copy",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "from",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "to",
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
              "copied": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "from": {
                      "type": "string",
                    },
                    "to": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "from",
                    "to",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "copied",
            ],
            "type": "object",
          },
        },
        "summary": "Copies a file, with its Import Settings, to a new Asset Path; the copy has an Asset Id of its own. Fails when the new path, or that of a file beside it, names a file or directory that exists.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.delete",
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
            "name": "dryRun",
            "required": false,
            "schema": {
              "type": "boolean",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "broken": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "file": {
                      "type": "string",
                    },
                    "ref": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "file",
                    "ref",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "deleted": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
              "mentions": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "file": {
                      "type": "string",
                    },
                    "line": {
                      "type": "integer",
                    },
                  },
                  "required": [
                    "file",
                    "line",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "reloaded": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "generation": {
                      "type": "integer",
                    },
                    "ref": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "ref",
                    "generation",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "deleted",
              "broken",
              "mentions",
              "reloaded",
            ],
            "type": "object",
          },
        },
        "summary": "Deletes a file, with its Import Settings and the file of its id, or a directory, and lists the references to what it deleted left in the other authored Assets, Import Settings and the Project Manifest, and the lines of the Game's code that mention a deleted path, which it never changes. With dryRun, only lists. Requested Assets of the deleted files reload, and so fail, at the start of a Step.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.extract",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "ref",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "to",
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
              "path": {
                "type": "string",
              },
              "rewritten": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
              "settings": {},
            },
            "required": [
              "path",
              "rewritten",
            ],
            "type": "object",
          },
        },
        "summary": "Writes an imported Asset, such as a model's Material or #scene, as the authored file \`to\` of its kind, in canonical form with an Asset Id of its own, and rewrites in place the references to it in every authored Asset, Import Settings and the Project Manifest. When the source file's Importer can remap the Asset, as the glTF Importer does a Material, also writes that remap to its Import Settings. The requested Assets the written files feed reload, so the model's import refers to the new file from the start of a Step.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.file",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "path",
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
              "assets": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "kind": {
                      "type": "string",
                    },
                    "path": {
                      "type": "string",
                    },
                    "ref": {
                      "type": "string",
                    },
                    "state": {
                      "enum": [
                        "loading",
                        "ready",
                        "failed",
                        "released",
                      ],
                    },
                  },
                  "required": [
                    "ref",
                    "path",
                    "kind",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "dependencies": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
              "error": {
                "type": "string",
              },
              "id": {
                "type": "string",
              },
              "importer": {
                "type": "string",
              },
              "kind": {
                "type": "string",
              },
              "path": {
                "type": "string",
              },
              "settings": {},
              "warnings": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "path",
              "assets",
            ],
            "type": "object",
          },
        },
        "summary": "Imports a source file afresh: the Importer that claims it, its Import Settings, why the import failed, and its Assets, those it imports to and those requested of it, with kind and state. For a file an Asset Kind claims, that kind, and the file as its Asset.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.file_changes",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "since",
            "required": false,
            "schema": {
              "type": "integer",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "cursor": {
                "type": "integer",
              },
              "paths": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "paths",
              "cursor",
            ],
            "type": "object",
          },
        },
        "summary": "Reads, from a cursor, the Asset Paths of the files added, changed or removed, as the Asset Sources told of them or the App wrote them.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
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
                    "look": {
                      "additionalProperties": false,
                      "properties": {
                        "hue": {
                          "type": "string",
                        },
                        "icon": {
                          "type": "string",
                        },
                        "label": {
                          "type": "string",
                        },
                      },
                      "required": [],
                      "type": "object",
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
        "summary": "Lists the Importers: the file endings each claims, the Asset Kinds it produces, the look it declares, and its Import Settings schema and defaults.",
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
              "cached": {
                "const": true,
              },
              "dependencies": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
              "details": {},
              "error": {
                "type": "string",
              },
              "generation": {
                "type": "integer",
              },
              "handle": {
                "type": "integer",
              },
              "id": {
                "type": "string",
              },
              "importer": {
                "type": "string",
              },
              "path": {
                "type": "string",
              },
              "pending": {
                "type": "boolean",
              },
              "previewed": {
                "const": true,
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
              "generation",
              "pending",
            ],
            "type": "object",
          },
        },
        "summary": "Describes a requested Asset: its canonical reference, its Asset Path and the Asset Id of its file, its Handle, its state, why it failed, and the import that made it.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.jobs",
        "paramStructure": "by-name",
        "params": [],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "baking": {
                "type": "integer",
              },
              "done": {
                "type": "integer",
              },
              "failed": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "error": {
                      "type": "string",
                    },
                    "path": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "path",
                    "error",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "importing": {
                "type": "integer",
              },
            },
            "required": [
              "importing",
              "baking",
              "done",
              "failed",
            ],
            "type": "object",
          },
        },
        "summary": "Counts the Asset loads and reloads under way: those reading their bytes, from Baked Data, a plain file or an import of the source file (importing), and those decoding them (baking); how many of the running batch finished (done, 0 once none runs); and the Asset Paths and errors of those that failed in the running batch, or else the last one.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.kinds",
        "paramStructure": "by-name",
        "params": [],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "kinds": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "extensions": {
                      "items": {
                        "type": "string",
                      },
                      "type": "array",
                    },
                    "id": {
                      "type": "string",
                    },
                    "look": {
                      "additionalProperties": false,
                      "properties": {
                        "hue": {
                          "type": "string",
                        },
                        "icon": {
                          "type": "string",
                        },
                        "label": {
                          "type": "string",
                        },
                      },
                      "required": [],
                      "type": "object",
                    },
                  },
                  "required": [
                    "id",
                    "extensions",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "kinds",
            ],
            "type": "object",
          },
        },
        "summary": "Lists the Asset Kinds, the file endings of the authored files each claims, and the look it declares.",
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
              "files": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "id": {
                      "type": "string",
                    },
                    "kind": {
                      "type": "string",
                    },
                    "path": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "path",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "files",
            ],
            "type": "object",
          },
        },
        "summary": "Lists the source files under a prefix, sorted by Asset Path: each with its Asset Id, if it has one, and for a file an Asset Kind claims, that kind.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.load",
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
              "generation": {
                "type": "integer",
              },
              "handle": {
                "type": "integer",
              },
            },
            "required": [
              "handle",
              "generation",
            ],
            "type": "object",
          },
        },
        "summary": "Requests an Asset unless it has been already; its data takes effect at the start of a Step.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.move",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "from",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "to",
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
              "mentions": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "file": {
                      "type": "string",
                    },
                    "line": {
                      "type": "integer",
                    },
                  },
                  "required": [
                    "file",
                    "line",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "moved": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "from": {
                      "type": "string",
                    },
                    "to": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "from",
                    "to",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
              "project": {
                "type": "boolean",
              },
              "rewritten": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "moved",
              "rewritten",
              "project",
              "mentions",
            ],
            "type": "object",
          },
        },
        "summary": "Moves a file, with its Import Settings and the file of its id, or a directory. Its Asset Id, which a file without one gets first, goes with it, so references hold and running Assets keep their Handles; references to it by path in authored Assets, Import Settings and the Project Manifest are rewritten by id in place, keeping their formatting. Relative paths in the imports of code, the moved code's own and others', are rewritten to name the same files. Lists the lines of code and HTML that name a moved file in another way, such as by an old path or a path put together at run time, which it never changes.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.preview",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "ref",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "json",
            "required": true,
            "schema": {},
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "generation": {
                "type": "integer",
              },
              "handle": {
                "type": "integer",
              },
            },
            "required": [
              "handle",
              "generation",
            ],
            "type": "object",
          },
        },
        "summary": "Gives an authored Asset, such as a Material of a .material.toml file, data decoded from JSON in place of its file's, requesting it if it was not; it takes effect at the start of a Step as a reload does, the file stays as it is, and asset.info marks it previewed. Any later reload reads the file again.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.read",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "path",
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
              "json": {},
            },
            "required": [
              "json",
            ],
            "type": "object",
          },
        },
        "summary": "Reads an authored Asset, such as a .scene.toml or .material.toml, an Import Settings file or a .json file, parsed into JSON: a .json file as JSON, any other as TOML.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.referrers",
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
              "referrers": {
                "items": {
                  "anyOf": [
                    {
                      "additionalProperties": false,
                      "properties": {
                        "component": {
                          "type": "string",
                        },
                        "entity": {
                          "type": "integer",
                        },
                        "field": {
                          "type": "string",
                        },
                        "sceneId": {
                          "type": "string",
                        },
                      },
                      "required": [
                        "entity",
                        "component",
                        "field",
                      ],
                      "type": "object",
                    },
                    {
                      "additionalProperties": false,
                      "properties": {
                        "field": {
                          "type": "string",
                        },
                        "resource": {
                          "type": "string",
                        },
                      },
                      "required": [
                        "resource",
                        "field",
                      ],
                      "type": "object",
                    },
                    {
                      "additionalProperties": false,
                      "properties": {
                        "asset": {
                          "type": "string",
                        },
                      },
                      "required": [
                        "asset",
                      ],
                      "type": "object",
                    },
                  ],
                },
                "type": "array",
              },
            },
            "required": [
              "referrers",
            ],
            "type": "object",
          },
        },
        "summary": "Lists what refers to a requested Asset: Entity fields, Scene Instance subtrees included, Resource fields, and the Assets whose data loaded it.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.release",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "ref",
            "required": true,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "cascade",
            "required": false,
            "schema": {
              "type": "boolean",
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "generation": {
                "type": "integer",
              },
              "handle": {
                "type": "integer",
              },
              "released": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "handle",
              "generation",
            ],
            "type": "object",
          },
        },
        "summary": "Drops a requested Asset's data at the start of a Step; its Handle stays, and a load before then undoes the release. With cascade, also releases each dependency its data loaded, transitively, that nothing but Assets of this release refers to, and lists the releases it queued.",
        "x-icicle-effect": "write",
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
              "generation": {
                "type": "integer",
              },
              "handle": {
                "type": "integer",
              },
            },
            "required": [
              "handle",
              "generation",
            ],
            "type": "object",
          },
        },
        "summary": "Reads an Asset again; the new data replaces the old under the same Handle at the start of a Step.",
        "x-icicle-effect": "write",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.resolve",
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
              "id": {
                "type": "string",
              },
              "kind": {
                "type": "string",
              },
              "lastPath": {
                "type": "string",
              },
              "path": {
                "type": "string",
              },
              "ref": {
                "type": "string",
              },
            },
            "required": [],
            "type": "object",
          },
        },
        "summary": "Says which Asset a reference, by Asset Id or Asset Path, or a bare id or path names: its canonical reference, when an Asset Kind is known, the id and path of its file, absent when there is none, and the kind. Of an id whose file is gone, lastPath is where it was.",
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
      {
        "name": "asset.unreferenced",
        "paramStructure": "by-name",
        "params": [
          {
            "name": "kind",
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
              "refs": {
                "items": {
                  "type": "string",
                },
                "type": "array",
              },
            },
            "required": [
              "refs",
            ],
            "type": "object",
          },
        },
        "summary": "Lists, sorted, the ready Assets nothing refers to, of one Asset Kind if given; releasing them leaves no referrer without its Asset.",
        "x-icicle-effect": "read",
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
            "name": "text",
            "required": false,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "base64",
            "required": false,
            "schema": {
              "type": "string",
            },
          },
          {
            "name": "create",
            "required": false,
            "schema": {
              "const": true,
            },
          },
        ],
        "result": {
          "name": "result",
          "schema": {
            "additionalProperties": false,
            "properties": {
              "reloaded": {
                "items": {
                  "additionalProperties": false,
                  "properties": {
                    "generation": {
                      "type": "integer",
                    },
                    "ref": {
                      "type": "string",
                    },
                  },
                  "required": [
                    "ref",
                    "generation",
                  ],
                  "type": "object",
                },
                "type": "array",
              },
            },
            "required": [
              "reloaded",
            ],
            "type": "object",
          },
        },
        "summary": "Writes a source file, given as JSON, text or base64 bytes, through the Asset Source that mounts its path; the requested Assets it feeds reload, taking effect at the start of a Step. JSON for a .toml file is written as TOML: the canonical text of a file an Asset Kind authors, such as .scene.toml or .material.toml, or of the .import.toml of a file an Importer claims, unchecked. References by path in the JSON are written by id. A file keeps its Asset Id; with create, it gets a new one, and the write fails when the file exists. Lists the reloads it queued.",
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
    "textures/a.png.import.toml": "",
    "scenes/main.scene.toml": "{}",
    // The source mounted at "@game/" shadows this one.
    "@game/hidden.txt": "",
  });
  expect(await client.call("asset.list", { prefix: "textures/" })).toEqual({
    files: [
      { path: "textures/a.png" },
      { path: "textures/a.png.import.toml" },
      { path: "textures/b.png" },
    ],
  });
  expect((await client.call("asset.list", {})).files.map((f) => f.path)).toEqual([
    "@game/white.txt",
    "scenes/main.scene.toml",
    "textures/a.png",
    "textures/a.png.import.toml",
    "textures/b.png",
  ]);
});

test("asset.kinds lists each Asset Kind with the file endings it claims and the look it declares", async () => {
  const { client } = await connect({});
  const { kinds } = await client.call("asset.kinds");
  expect(kinds).toContainEqual({
    id: "icicle.scene",
    extensions: [".scene.toml"],
    look: { label: "Scene", icon: "scene", hue: "scene" },
  });
  expect(kinds).toContainEqual({
    id: "game.surface",
    extensions: [".game.surface.toml"],
    look: { label: "Surface", icon: "material", hue: "material" },
  });
  expect(kinds).toContainEqual({ id: "game.text", extensions: [] });
});

test("asset.file gives the kind of a file an Asset Kind claims, and lists the file as its Asset", async () => {
  const { app, client } = await connect({ "s.scene.toml": "" });
  expect(await client.call("asset.file", { path: "s.scene.toml" })).toEqual({
    path: "s.scene.toml",
    kind: "icicle.scene",
    assets: [{ ref: "icicle.scene:s.scene.toml", path: "s.scene.toml", kind: "icicle.scene" }],
  });
  app.assets.load("icicle.scene:s.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect((await client.call("asset.file", { path: "s.scene.toml" })).assets).toEqual([
    {
      ref: "icicle.scene:s.scene.toml",
      path: "s.scene.toml",
      kind: "icicle.scene",
      state: "ready",
    },
  ]);
});

test("asset.info describes a requested Asset: its Handle, state and why it failed", async () => {
  const { app, client, fail } = await connect({ "a.txt": "hi", "b.txt": "bad" });
  app.assets.load("game.text:a.txt");
  app.assets.load("game.text:b.txt");
  expect(await client.call("asset.info", { ref: "game.text:./a.txt" })).toEqual({
    ref: "game.text:a.txt",
    path: "a.txt",
    handle: 1,
    state: "loading",
    generation: 1,
    pending: true,
  });
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.info", { ref: "game.text:a.txt" })).toMatchObject({
    state: "ready",
  });
  expect(await client.call("asset.info", { ref: "game.text:b.txt" })).toEqual({
    ref: "game.text:b.txt",
    path: "b.txt",
    handle: 2,
    state: "failed",
    generation: 1,
    pending: false,
    error: "the text is bad",
  });

  expect(await fail("asset.info", { ref: "game.text:c.txt" })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "ref",
    candidates: ["game.text:a.txt", "game.text:b.txt"],
  });
  expect(await fail("asset.info", { ref: "game.text:../a.txt" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ref",
    message: 'Invalid params: "ref" is invalid: Asset Path "../a.txt" cannot contain "..".',
  });
});

test("asset.load requests an Asset once; loading it again changes nothing", async () => {
  const { app, client, fail } = await connect({ "a.txt": "hi" });
  expect(await client.call("asset.load", { ref: "game.text:./a.txt" })).toEqual({
    handle: 1,
    generation: 1,
  });
  expect(await client.call("asset.load", { ref: "game.text:a.txt" })).toEqual({
    handle: 1,
    generation: 1,
  });
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(1)).toBe("hi");
  expect(await client.call("asset.info", { ref: "game.text:a.txt" })).toMatchObject({
    state: "ready",
    generation: 1,
  });
  expect(await fail("asset.load", { ref: "game.nope:a.txt" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ref",
  });
});

test("asset.release drops an Asset's data at the start of a Step, and asset.changes lists the release", async () => {
  const { app, client } = await connect({ "a.txt": "hi" });
  await client.call("asset.load", { ref: "game.text:a.txt" });
  await app.assets.settled();
  app.step(0);

  expect(await client.call("asset.release", { ref: "game.text:./a.txt" })).toEqual({
    handle: 1,
    generation: 2,
  });
  expect(await client.call("asset.info", { ref: "game.text:a.txt" })).toMatchObject({
    state: "ready",
    generation: 2,
    pending: true,
  });
  app.step(0);
  expect(app.assets.get(1)).toBeUndefined();
  expect(await client.call("asset.changes", { since: 1 })).toEqual({
    events: [{ ref: "game.text:a.txt", handle: 1, generation: 2, event: "released" }],
    cursor: 2,
  });
});

test("asset.release with cascade also releases the dependencies nothing else refers to, and lists the releases", async () => {
  const { app, client } = await connect({
    "m.list": "game.text:a.txt\ngame.text:b.txt",
    "a.txt": "a",
    "b.txt": "b",
  });
  await client.call("asset.load", { ref: "game.list:m.list" });
  await app.assets.settled();
  app.step(0);
  app.world.spawn([Label, { text: app.assets.load("game.text:b.txt") }]);

  expect(await client.call("asset.release", { ref: "game.list:m.list", cascade: true })).toEqual({
    handle: 1,
    generation: 2,
    released: ["game.list:m.list", "game.text:a.txt"],
  });
  app.step(0);
  expect(await client.call("asset.changes", { since: 3 })).toEqual({
    events: [
      { ref: "game.list:m.list", handle: 1, generation: 2, event: "released" },
      { ref: "game.text:a.txt", handle: 2, generation: 2, event: "released" },
    ],
    cursor: 5,
  });
});

test("asset.release fails with icicle.unknown_name for a reference no Asset has", async () => {
  const { client, fail } = await connect({ "a.txt": "hi" });
  await client.call("asset.load", { ref: "game.text:a.txt" });
  expect(await fail("asset.release", { ref: "game.text:b.txt" })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "ref",
    message: 'There is no requested Asset "game.text:b.txt".',
    candidates: ["game.text:a.txt"],
  });
  expect(await fail("asset.release", { ref: "game.nope:a.txt" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ref",
  });
});

test("asset.referrers lists what refers to a requested Asset, and fails for a reference no Asset has", async () => {
  const { app, client, fail } = await connect({});
  const a = app.assets.load("game.text:a.txt");
  const sign = app.world.spawn([SceneId, "sign"], [Label, { text: a }]);
  const plain = app.world.spawn([Label, { text: a }]);

  expect(await client.call("asset.referrers", { ref: "game.text:./a.txt" })).toEqual({
    referrers: [
      { entity: sign, sceneId: "sign", component: "game.Label", field: "text" },
      { entity: plain, component: "game.Label", field: "text" },
    ],
  });
  expect(await fail("asset.referrers", { ref: "game.text:b.txt" })).toMatchObject({
    kind: "icicle.unknown_name",
    candidates: ["game.text:a.txt"],
  });
  expect(await fail("asset.referrers", { ref: "game.nope:a.txt" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ref",
  });
});

test("asset.unreferenced lists the ready Assets nothing refers to, of one kind if given", async () => {
  const { app, client } = await connect({ "a.txt": "a", "b.txt": "b" });
  const [a] = [app.assets.load("game.text:a.txt"), app.assets.load("game.text:b.txt")];
  app.assets.load("game.text:missing.txt");
  await app.assets.settled();
  app.step(0);
  app.world.spawn([Label, { text: a }]);

  expect(await client.call("asset.unreferenced", {})).toEqual({ refs: ["game.text:b.txt"] });
  expect(await client.call("asset.unreferenced", { kind: "game.list" })).toEqual({ refs: [] });
});

test("asset.unreferenced fails with icicle.unknown_name for a kind no Asset Kind is registered as", async () => {
  const { fail } = await connect({});
  expect(await fail("asset.unreferenced", { kind: "game.txt" })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "kind",
    message: 'There is no Asset Kind "game.txt".',
    candidates: ["game.text"],
  });
});

test("asset.info tells a reload still in flight from the result it will replace, by generation", async () => {
  const { app, client } = await connect({ "b.txt": "bad" });
  app.assets.load("game.text:b.txt");
  expect(await client.call("asset.info", { ref: "game.text:b.txt" })).toEqual({
    ref: "game.text:b.txt",
    path: "b.txt",
    handle: 1,
    state: "loading",
    generation: 1,
    pending: true,
  });
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.info", { ref: "game.text:b.txt" })).toMatchObject({
    state: "failed",
    generation: 1,
    pending: false,
  });

  expect(await client.call("asset.reload", { ref: "game.text:b.txt" })).toEqual({
    handle: 1,
    generation: 2,
  });
  await app.assets.settled();
  // The old failure stands until the reload takes effect at the start of a Step.
  expect(await client.call("asset.info", { ref: "game.text:b.txt" })).toMatchObject({
    state: "failed",
    generation: 2,
    pending: true,
  });
  app.step(0);
  expect(await client.call("asset.info", { ref: "game.text:b.txt" })).toMatchObject({
    state: "failed",
    generation: 2,
    pending: false,
  });
});

test("asset.changes reads, from a cursor, each load that took effect with its generation", async () => {
  const { app, client } = await connect({ "a.txt": "hi", "b.txt": "bad" });
  expect(await client.call("asset.changes", {})).toEqual({ events: [], cursor: 0 });
  await client.call("asset.load", { ref: "game.text:a.txt" });
  await client.call("asset.load", { ref: "game.text:b.txt" });
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.changes", { since: 0 })).toEqual({
    events: [
      { ref: "game.text:a.txt", handle: 1, generation: 1, event: "loaded" },
      {
        ref: "game.text:b.txt",
        handle: 2,
        generation: 1,
        event: "failed",
        error: "the text is bad",
      },
    ],
    cursor: 2,
  });

  await client.call("asset.reload", { ref: "game.text:a.txt" });
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.changes", { since: 2 })).toEqual({
    events: [{ ref: "game.text:a.txt", handle: 1, generation: 2, event: "reloaded" }],
    cursor: 3,
  });
});

test("a subscriber to asset.changes hears that a reload took effect, without asking again", async () => {
  const { app, client } = await connect({ "a.txt": "hi" });
  const inbox: { params: Record<string, unknown> }[] = [];
  const pushing = createInspectionClient(
    serveInspection(app, { notify: (message) => inbox.push(JSON.parse(message)) }),
  );
  const { subscription } = await pushing.call("rpc.subscribe", { method: "asset.changes" });
  const { generation } = await client.call("asset.reload", { ref: "game.text:a.txt" });
  await app.assets.settled();
  expect(inbox).toEqual([]);
  app.step(0);
  expect(inbox.map((n) => n.params)).toEqual([
    {
      subscription,
      result: {
        events: [{ ref: "game.text:a.txt", handle: 1, generation, event: "loaded" }],
        cursor: 1,
      },
    },
  ]);
});

test("asset.write changes a source file, whose Asset reloads under the same Handle at the start of a Step", async () => {
  const { app, client } = await connect({ "a.txt": "old" });
  const a = app.assets.load("game.text:a.txt");
  await app.assets.settled();
  app.step(0);

  expect(await client.call("asset.write", { path: "./a.txt", base64: btoa("new") })).toEqual({
    reloaded: [{ ref: "game.text:a.txt", generation: 2 }],
  });
  expect(app.assets.info(a)).toMatchObject({ generation: 2, pending: true });
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(a)).toBe("new");

  await client.call("asset.write", { path: "dir/b.txt", json: { n: 1 } });
  const b = app.assets.load("game.text:dir/b.txt");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(b)).toBe('{\n  "n": 1\n}\n');
  expect((await client.call("asset.list", { prefix: "dir/" })).files.map((f) => f.path)).toEqual([
    "dir/b.txt",
  ]);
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
  expect(await fail({ path: "a.txt" })).toMatchObject({
    kind: "icicle.invalid_params",
    message: "Invalid params: params must give exactly one of json, text and base64.",
  });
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

test("asset.read parses an authored Asset, Import Settings or .json file: the first two as TOML, the last as JSON", async () => {
  const { client } = await connect({
    "m.game.surface.toml": '# A material\nshadingModel = "game.lit@1"\n[params]\nrough = 0.5\n',
    "s.scene.toml": 'format = "icicle.scene@1"\nentities = []\n',
    [`a.png${importSettingsSuffix}`]: "srgb = false\n",
    "notes/d.json": "[1, 2]",
  });
  const read = async (path: string) => (await client.call("asset.read", { path })).json;
  expect(await read("m.game.surface.toml")).toEqual({
    shadingModel: "game.lit@1",
    params: { rough: 0.5 },
  });
  expect(await read("s.scene.toml")).toEqual({ format: "icicle.scene@1", entities: [] });
  expect(await read(`a.png${importSettingsSuffix}`)).toEqual({ srgb: false });
  expect(await read("notes/d.json")).toEqual([1, 2]);
});

test("asset.read fails for a file that is not a document or does not exist, and with icicle.bad_state where it does not parse", async () => {
  const { fail } = await connect({
    "a.png": "png",
    "bad.game.surface.toml": 'shadingModel = "x"\nrough = \n',
  });
  for (const path of ["a.png", "a.png#frame"]) {
    expect(await fail("asset.read", { path })).toMatchObject({
      kind: "icicle.invalid_params",
      path: "path",
    });
  }
  expect(await fail("asset.read", { path: "bda.game.surface.toml" })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "path",
    candidates: ["bad.game.surface.toml"],
  });
  expect(await fail("asset.read", { path: "bad.game.surface.toml" })).toMatchObject({
    kind: "icicle.bad_state",
    message: expect.stringMatching(/"bad\.game\.surface\.toml": line 2, column \d+/),
  });
});

test("asset.write with create writes a new file, and fails without changing one that exists", async () => {
  const { client, fail } = await connect({ "m.game.surface.toml": "a = 0\n" });
  expect(
    await fail("asset.write", { path: "m.game.surface.toml", json: { a: 1 }, create: true }),
  ).toMatchObject({ kind: "icicle.conflict", path: "path" });
  expect(await client.call("asset.read", { path: "m.game.surface.toml" })).toEqual({
    json: { a: 0 },
  });
  await client.call("asset.write", { path: "n.game.surface.toml", json: { a: 1 }, create: true });
  expect(await client.call("asset.read", { path: "n.game.surface.toml" })).toEqual({
    json: { a: 1 },
  });
});

test("asset.write with create fails, writing nothing, when it cannot tell whether the file exists", async () => {
  const source = memoryAssetSource("game.files", { "m.game.surface.toml": "a = 0\n" });
  const read = source.read.bind(source);
  const { fail } = await connect(
    {},
    {
      ...source,
      read: (path) =>
        path === "m.game.surface.toml" ? Promise.reject(new Error("EACCES")) : read(path),
    },
  );
  expect(
    await fail("asset.write", { path: "m.game.surface.toml", json: { a: 1 }, create: true }),
  ).toMatchObject({ message: expect.stringMatching(/EACCES/) });
  expect(new TextDecoder().decode(await read("m.game.surface.toml"))).toBe("a = 0\n");
});

test("asset.preview gives an authored Asset new data at the start of a Step under its Handle, leaving its file; a reload reads the file again", async () => {
  const { app, client } = await connect({ "m.game.surface.toml": "rough = 0.5", "a.txt": "hi" });
  const m = app.assets.load("game.surface:m.game.surface.toml");
  await app.assets.settled();
  app.step(0);
  const { cursor } = await client.call("asset.changes", {});

  expect(
    await client.call("asset.preview", {
      ref: "game.surface:./m.game.surface.toml",
      json: { rough: 0.9, base: "game.text:a.txt" },
    }),
  ).toEqual({ handle: m, generation: 2 });
  expect(app.assets.get(m)).toBe("rough = 0.5");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(m)).toBe('rough = 0.9\nbase = "game.text:a.txt"\n');
  expect(
    await client.call("asset.info", { ref: "game.surface:m.game.surface.toml" }),
  ).toMatchObject({
    handle: m,
    state: "ready",
    previewed: true,
  });
  const { handle: a } = await client.call("asset.info", { ref: "game.text:a.txt" });
  expect(app.assets.dependsOn(m)).toEqual([a]);
  expect((await client.call("asset.changes", { since: cursor })).events).toMatchObject([
    { ref: "game.text:a.txt", event: "loaded" },
    { ref: "game.surface:m.game.surface.toml", event: "reloaded", generation: 2 },
  ]);
  expect(await client.call("asset.read", { path: "m.game.surface.toml" })).toEqual({
    json: { rough: 0.5 },
  });

  await client.call("asset.reload", { ref: "game.surface:m.game.surface.toml" });
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(m)).toBe("rough = 0.5");
  expect(
    await client.call("asset.info", { ref: "game.surface:m.game.surface.toml" }),
  ).not.toHaveProperty("previewed");
});

test("asset.preview of an Asset not yet requested requests it, and its data loads from the preview, the file not even there", async () => {
  const { app, client } = await connect({});
  const { handle } = await client.call("asset.preview", {
    ref: "game.surface:new.game.surface.toml",
    json: { rough: 1 },
  });
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(handle)).toBe("rough = 1\n");
  expect((await client.call("asset.changes", {})).events).toMatchObject([
    { ref: "game.surface:new.game.surface.toml", event: "loaded" },
  ]);
});

test("asset.preview fails, changing nothing, for a reference that is no authored file's Asset, or JSON its kind does not decode", async () => {
  const { app, fail } = await connect({
    "m.game.surface.toml": "rough = 0.5",
    "a.game.list.toml": "",
  });
  const m = app.assets.load("game.surface:m.game.surface.toml");
  await app.assets.settled();
  app.step(0);
  for (const ref of [
    "game.surface:m.game.surface.toml#part",
    "game.text:m.game.surface.toml",
    "game.surface:m.txt",
    "game.list:a.game.list.toml",
    "game.nope:m.game.surface.toml",
  ]) {
    expect(await fail("asset.preview", { ref, json: {} })).toMatchObject({
      kind: "icicle.invalid_params",
      path: "ref",
    });
  }
  expect(
    await fail("asset.preview", { ref: "game.surface:m.game.surface.toml", json: { rough: "x" } }),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "json",
    details: { issues: [{ path: "rough", message: "must be a number" }] },
  });
  expect(app.assets.info(m)).toMatchObject({ generation: 1, pending: false });
  // Nothing else was requested.
  expect(() => app.assets.info(m + 1)).toThrow(RangeError);
});

test("asset.preview leaves the World Hash as it is without the preview", async () => {
  const hashed = async (json?: JsonValue) => {
    const { app, client } = await connect({ "m.game.surface.toml": "rough = 0.5" });
    const m = app.assets.load("game.surface:m.game.surface.toml");
    app.world.spawn([Skin, { surface: m }]);
    await app.assets.settled();
    app.step(0);
    if (json) await client.call("asset.preview", { ref: "game.surface:m.game.surface.toml", json });
    await app.assets.settled();
    app.step(0);
    return [app.assets.get(m), (await client.call("world.hash")).hash];
  };
  const [plain, hash] = await hashed();
  const [previewed, previewedHash] = await hashed({ rough: 0.9 });
  expect([plain, previewed]).toEqual(["rough = 0.5", "rough = 0.9\n"]);
  expect(previewedHash).toBe(hash);
});

test("asset.jobs counts the loads reading their bytes, those decoding them and those the batch finished, with its failures, and starts the count over once none runs", async () => {
  /** Releases each file's read, and each decode, only when the test opens its gate. */
  const gates = new Map<string, () => void>();
  const gate = (name: string) => new Promise<void>((open) => gates.set(name, open));
  const open = async (name: string) => {
    await vi.waitFor(() => expect(gates.has(name)).toBe(true));
    gates.get(name)?.();
    gates.delete(name);
  };
  const files = memoryAssetSource("game.files", { "a.txt": "a", "b.txt": "b", "bad.txt": "x" });
  const slow: AssetKind<string> = {
    id: "game.slow",
    async decode(bytes) {
      const s = new TextDecoder().decode(bytes);
      await gate(`decode ${s}`);
      return s;
    },
  };
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetKindKind, slow).add(AssetSourceKind, {
        ...files,
        read: async (path: string) => {
          await gate(path);
          return files.read(path);
        },
      });
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const jobs = () => client.call("asset.jobs");

  expect(await jobs()).toEqual({ importing: 0, baking: 0, done: 0, failed: [] });
  app.assets.load("game.slow:a.txt");
  app.assets.load("game.slow:b.txt");
  app.assets.load("game.slow:missing.txt");
  expect(await jobs()).toEqual({ importing: 3, baking: 0, done: 0, failed: [] });
  await open("a.txt");
  await vi.waitFor(async () => expect(await jobs()).toMatchObject({ importing: 2, baking: 1 }));
  await open("missing.txt");
  await vi.waitFor(async () =>
    expect(await jobs()).toEqual({
      importing: 1,
      baking: 1,
      done: 1,
      failed: [{ path: "missing.txt", error: 'No file "missing.txt".' }],
    }),
  );
  await open("decode a");
  await vi.waitFor(async () => expect(await jobs()).toMatchObject({ baking: 0, done: 2 }));
  await open("b.txt");
  await open("decode b");
  await app.assets.settled();
  // The batch is over: its count starts over, its failures stay until the next one starts.
  expect(await jobs()).toEqual({
    importing: 0,
    baking: 0,
    done: 0,
    failed: [{ path: "missing.txt", error: 'No file "missing.txt".' }],
  });
  app.assets.load("game.slow:bad.txt");
  expect(await jobs()).toEqual({ importing: 1, baking: 0, done: 0, failed: [] });
  await open("bad.txt");
  await open("decode x");
  await app.assets.settled();
  await app.dispose();
});

test("asset.copy copies a file with its Import Settings to a new path, and fails, writing nothing, onto one that exists", async () => {
  const settings = `models/hero.vrm${importSettingsSuffix}`;
  const { client, fail } = await connect({
    "a.game.surface.toml": "rough = 1",
    "models/hero.vrm": "bytes",
    [settings]: "scale = 2\n",
  });
  expect(
    await client.call("asset.copy", { from: "models/hero.vrm", to: "models/hero-2.vrm" }),
  ).toEqual({
    copied: [
      { from: "models/hero.vrm", to: "models/hero-2.vrm" },
      { from: settings, to: `models/hero-2.vrm${importSettingsSuffix}` },
    ],
  });
  expect((await client.call("asset.list", { prefix: "models/" })).files.map((f) => f.path)).toEqual(
    ["models/hero-2.vrm", `models/hero-2.vrm${importSettingsSuffix}`, "models/hero.vrm", settings],
  );
  expect(
    await client.call("asset.read", { path: `models/hero-2.vrm${importSettingsSuffix}` }),
  ).toEqual({ json: { scale: 2 } });
  expect(
    await fail("asset.copy", { from: "models/hero.vrm", to: "a.game.surface.toml" }),
  ).toMatchObject({
    kind: "icicle.conflict",
    path: "to",
  });
  expect(await client.call("asset.read", { path: "a.game.surface.toml" })).toEqual({
    json: { rough: 1 },
  });
  expect(
    await fail("asset.copy", { from: "none.game.surface.toml", to: "b.game.surface.toml" }),
  ).toMatchObject({
    kind: "icicle.unknown_name",
    path: "from",
  });
});
