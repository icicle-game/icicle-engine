import { expect, test } from "vitest";
import type { AppSession } from "../app-session.ts";
import { enUS } from "../i18n/en-US/index.ts";
import { zhCN } from "../i18n/zh-CN/index.ts";
import { createAssetCatalogue } from "./catalogue.ts";
import { entriesIn, typesIn } from "./entries.ts";

const KINDS: Readonly<Record<string, string>> = {
  ".glb": "icicle.gltf",
  ".material.toml": "icicle.material",
  ".scene.toml": "icicle.scene",
  ".png": "icicle.texture",
  ".jpg": "icicle.texture",
};

/** The catalogue of an App with these files, those with an Asset Id in `ids`. */
async function catalogue(paths: readonly string[], ids: Readonly<Record<string, string>> = {}) {
  const claims = (kinds: readonly string[], more: object) =>
    Object.entries(KINDS)
      .filter(([, id]) => kinds.includes(id))
      .map(([extension, id]) => ({ id, extensions: [extension], ...more }));
  const answers: Readonly<Record<string, unknown>> = {
    "asset.kinds": { kinds: claims(["icicle.material", "icicle.scene"], {}) },
    "asset.importers": {
      importers: claims(["icicle.gltf", "icicle.texture"], { produces: [] }),
    },
    "asset.file_changes": { paths: [], cursor: 1 },
    "asset.list": {
      files: paths.map((path) => ({ path, ...(ids[path] !== undefined && { id: ids[path] }) })),
    },
  };
  const call = async (method: string) => answers[method];
  const made = createAssetCatalogue({
    call,
    once: call,
    onReplaced() {},
  } as unknown as AppSession);
  await made.pull();
  return made;
}
const assets = await catalogue([
  "README.md",
  "materials/Chrome.material.toml",
  "materials/red_wall.material.toml",
  "models/hero.glb",
  "models/props/crate.glb",
  "scenes/main.scene.toml",
  "textures/smoke.png",
]);

test("a folder shows its subfolders, then its files, each by name", () => {
  const shown = (folder: string, made: readonly string[] = []) =>
    entriesIn(assets, enUS, folder, { made }).map((e) => `${e.folder ? "d" : "f"} ${e.path}`);
  expect(shown("")).toEqual(["d materials", "d models", "d scenes", "d textures", "f README.md"]);
  expect(shown("models")).toEqual(["d models/props", "f models/hero.glb"]);
  // A folder made but holding nothing yet shows too.
  expect(shown("models", ["models/empty", "elsewhere/x"])).toEqual([
    "d models/empty",
    "d models/props",
    "f models/hero.glb",
  ]);
  expect(entriesIn(assets, enUS, "models")[1]).toEqual({
    path: "models/hero.glb",
    name: "hero",
    folder: false,
    kind: "icicle.gltf",
  });
});

test("a file is named without its ending, unless another file of its folder has that name and type", async () => {
  const named = async (paths: readonly string[], text = "") =>
    entriesIn(await catalogue(paths), enUS, "", { text }).map((e) => e.name);
  expect(await named(["floor.material.toml", "floor.png", "floor.scene.toml"])).toEqual([
    "floor",
    "floor",
    "floor",
  ]);
  expect(await named(["a.jpg", "a.material.toml", "a.png", "b.png"])).toEqual([
    "a",
    "a.jpg",
    "a.png",
    "b",
  ]);
  expect(await named(["data.csv", "data.json"])).toEqual(["data.csv", "data.json"]);
  // Two folders' files are two, and one the filter hides still shares the name.
  expect(await named(["x/a.jpg", "y/a.png"], "a")).toEqual(["a", "a"]);
  expect(await named(["a.jpg", "a.png"], "jpg")).toEqual(["a.jpg"]);
});

test("files go by name, then by type, or by type first", async () => {
  const files = await catalogue([
    "b.material.toml",
    "a.scene.toml",
    "a.material.toml",
    "c.glb",
    "z/x.png",
  ]);
  const shown = (by: "name" | "type") => entriesIn(files, enUS, "", { by }).map((e) => e.path);
  expect(shown("name")).toEqual([
    "z",
    "a.material.toml",
    "a.scene.toml",
    "b.material.toml",
    "c.glb",
  ]);
  expect(shown("type")).toEqual([
    "z",
    "a.material.toml",
    "b.material.toml",
    "c.glb",
    "a.scene.toml",
  ]);
});

test("a filter finds the files under the folder whose name has its words, and t: those of a type by its label or id", () => {
  const found = (folder: string, text: string, msg = enUS) =>
    entriesIn(assets, msg, folder, { text }).map((e) => e.path);
  expect(found("", "RED")).toEqual(["materials/red_wall.material.toml"]);
  expect(found("", "t:material")).toEqual([
    "materials/Chrome.material.toml",
    "materials/red_wall.material.toml",
  ]);
  expect(found("", "t:model")).toEqual(["models/props/crate.glb", "models/hero.glb"]);
  expect(found("", "t:icicle.gltf")).toEqual(["models/props/crate.glb", "models/hero.glb"]);
  expect(found("", "t:纹理", zhCN)).toEqual(["textures/smoke.png"]);
  expect(found("", "t:Material red", zhCN)).toEqual(["materials/red_wall.material.toml"]);
  expect(found("models", "t:model crate")).toEqual(["models/props/crate.glb"]);
  expect(found("scenes", "red")).toEqual([]);
});

test("a filter finds a file by its Asset Id, whole or from its start, by a reference to it and by its path", async () => {
  const files = await catalogue(["a/floor.material.toml", "a/wall.material.toml", "floor.png"], {
    "a/floor.material.toml": "fraar1aaaa",
    "a/wall.material.toml": "fra22aaaaa",
  });
  const found = (text: string) => entriesIn(files, enUS, "", { text }).map((e) => e.path);
  for (const text of [
    "fraar1aaaa",
    "FRAAR1",
    "icicle.material:fraar1aaaa",
    "icicle.material:a/floor.material.toml",
    "a/floor",
  ])
    expect(found(text), text).toEqual(["a/floor.material.toml"]);
  // Three characters are as likely a name.
  expect(found("fra")).toEqual([]);
  expect(found("fraar1aaab")).toEqual([]);
});

test("types narrow to the files of any of them under the folder, and typesIn lists those there are by label", () => {
  const found = (folder: string, ...types: string[]) =>
    entriesIn(assets, enUS, folder, { types: new Set(types) }).map((e) => e.path);
  expect(found("", "icicle.gltf", "icicle.texture")).toEqual([
    "models/props/crate.glb",
    "models/hero.glb",
    "textures/smoke.png",
  ]);
  expect(found("models", "icicle.texture")).toEqual([]);
  expect(typesIn(assets, enUS, "")).toEqual([
    "",
    "icicle.material",
    "icicle.gltf",
    "icicle.scene",
    "icicle.texture",
  ]);
  expect(typesIn(assets, enUS, "models")).toEqual(["icicle.gltf"]);
});
