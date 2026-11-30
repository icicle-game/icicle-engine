import { expect, test } from "vitest";
import { enUS } from "../i18n/en-US/index.ts";
import { zhCN } from "../i18n/zh-CN/index.ts";
import { entriesIn, typesIn } from "./entries.ts";
import { kindLook } from "./looks.ts";

const KINDS: Readonly<Record<string, string>> = {
  ".glb": "icicle.gltf",
  ".material.toml": "icicle.material",
  ".scene.toml": "icicle.scene",
  ".png": "icicle.texture",
  ".jpg": "icicle.texture",
};
const ending = (path: string) =>
  Object.keys(KINDS).find((e) => path.endsWith(e)) ?? path.slice(path.lastIndexOf("."));

/** The catalogue's side: the Project's own files and what claims them. */
const catalogue = (paths: readonly string[]) => ({
  paths,
  kindOf: (path: string) => KINDS[ending(path)] ?? "",
  split: (path: string): [string, string] => [
    path.slice(0, path.length - ending(path).length),
    ending(path),
  ],
  lookOf: (id: string) =>
    kindLook(id, id === "icicle.material" ? { label: "Material" } : undefined),
});
const assets = catalogue([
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

test("a file is named without its ending, unless another file of its folder has that name and type", () => {
  const named = (paths: readonly string[], text = "") =>
    entriesIn(catalogue(paths), enUS, "", { text }).map((e) => e.name);
  expect(named(["floor.material.toml", "floor.png", "floor.scene.toml"])).toEqual([
    "floor",
    "floor",
    "floor",
  ]);
  expect(named(["a.jpg", "a.material.toml", "a.png", "b.png"])).toEqual([
    "a",
    "a.jpg",
    "a.png",
    "b",
  ]);
  expect(named(["data.csv", "data.json"])).toEqual(["data.csv", "data.json"]);
  // Two folders' files are two, and one the filter hides still shares the name.
  expect(named(["x/a.jpg", "y/a.png"], "a")).toEqual(["a", "a"]);
  expect(named(["a.jpg", "a.png"], "jpg")).toEqual(["a.jpg"]);
});

test("files go by name, then by type, or by type first", () => {
  const files = catalogue([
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
