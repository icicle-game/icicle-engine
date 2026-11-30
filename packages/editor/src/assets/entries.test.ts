import { expect, test } from "vitest";
import { entriesIn } from "./entries.ts";

/** The catalogue's side: the Project's own files and what claims them. */
const assets = {
  paths: [
    "README.md",
    "materials/Chrome.material.toml",
    "materials/red_wall.material.toml",
    "models/hero.glb",
    "models/props/crate.glb",
    "scenes/main.scene.toml",
    "textures/smoke.png",
  ],
  kindOf: (path: string) =>
    path.endsWith(".glb")
      ? "icicle.gltf"
      : path.endsWith(".material.toml")
        ? "icicle.material"
        : "",
};

test("a folder shows its subfolders, then its files, each by name", () => {
  const shown = (folder: string, more: readonly string[] = []) =>
    entriesIn(assets, folder, "", more).map((e) => `${e.folder ? "d" : "f"} ${e.path}`);
  expect(shown("")).toEqual(["d materials", "d models", "d scenes", "d textures", "f README.md"]);
  expect(shown("models")).toEqual(["d models/props", "f models/hero.glb"]);
  // A folder made but holding nothing yet shows too.
  expect(shown("models", ["models/empty", "elsewhere/x"])).toEqual([
    "d models/empty",
    "d models/props",
    "f models/hero.glb",
  ]);
  expect(entriesIn(assets, "models", "")[1]).toEqual({
    path: "models/hero.glb",
    name: "hero.glb",
    folder: false,
    kind: "icicle.gltf",
  });
});

test("a filter finds the files under the folder whose name has its words, and t: those of a kind", () => {
  const found = (folder: string, text: string) =>
    entriesIn(assets, folder, text).map((e) => e.path);
  expect(found("", "RED")).toEqual(["materials/red_wall.material.toml"]);
  expect(found("", "t:material")).toEqual([
    "materials/Chrome.material.toml",
    "materials/red_wall.material.toml",
  ]);
  expect(found("", "t:model")).toEqual(["models/props/crate.glb", "models/hero.glb"]);
  expect(found("models", "t:model crate")).toEqual(["models/props/crate.glb"]);
  expect(found("scenes", "red")).toEqual([]);
});
