import { expect, test } from "vitest";
import { assetKind, assetLook, entriesIn, type KindTable } from "./entries.ts";

const table: KindTable = {
  kinds: [
    { id: "icicle.scene", extensions: [".iscene"] },
    { id: "icicle.material", extensions: [".imaterial"] },
    { id: "icicle.vfx", extensions: [".ivfx"] },
  ],
  importers: [
    {
      id: "icicle.gltf",
      extensions: [".glb", ".gltf"],
      produces: ["icicle.mesh", "icicle.scene"],
    },
    { id: "icicle.image", extensions: [".png"], produces: ["icicle.texture"] },
  ],
};

const paths = [
  "@game/white.png",
  "README.md",
  "materials/Chrome.imaterial",
  "materials/red_wall.imaterial",
  "models/hero.glb",
  "models/hero.glb.iimport",
  "models/props/crate.glb",
  "scenes/main.iscene",
  "textures/smoke.png",
];

test("a file's kind is its authored Asset Kind, else the one kind its Importer makes, else the Importer's own id", () => {
  expect(assetKind("scenes/main.iscene", table)).toBe("icicle.scene");
  expect(assetKind("textures/smoke.PNG", table)).toBe("icicle.texture");
  expect(assetKind("models/hero.glb", table)).toBe("icicle.gltf");
  expect(assetKind("README.md", table)).toBe("");
});

test("each kind has its icon, and its type stripe from the asset type colors", () => {
  expect(assetLook("icicle.scene")).toEqual({ icon: "scene", stripe: "scene" });
  expect(assetLook("icicle.gltf")).toEqual({ icon: "model", stripe: "mesh" });
  expect(assetLook("icicle.material")).toEqual({ icon: "material", stripe: "material" });
  expect(assetLook("icicle.texture")).toEqual({ icon: "texture", stripe: "texture" });
  expect(assetLook("icicle.vfx")).toEqual({ icon: "vfx", stripe: "vfx" });
  expect(assetLook("icicle.animationClip")).toEqual({ icon: "animation", stripe: "animation" });
  expect(assetLook("")).toEqual({ icon: "file", stripe: "other" });
});

test("a folder shows its subfolders, then its files, each by name, without Import Settings or package Assets", () => {
  const shown = (folder: string, more: readonly string[] = []) =>
    entriesIn(paths, folder, "", table, more).map((e) => `${e.folder ? "d" : "f"} ${e.path}`);
  expect(shown("")).toEqual(["d materials", "d models", "d scenes", "d textures", "f README.md"]);
  expect(shown("models")).toEqual(["d models/props", "f models/hero.glb"]);
  // A folder made but holding nothing yet shows too.
  expect(shown("models", ["models/empty", "elsewhere/x"])).toEqual([
    "d models/empty",
    "d models/props",
    "f models/hero.glb",
  ]);
  expect(entriesIn(paths, "models", "", table)[1]).toEqual({
    path: "models/hero.glb",
    name: "hero.glb",
    folder: false,
    kind: "icicle.gltf",
  });
});

test("a filter finds the files under the folder whose name has its words, and t: those of a kind", () => {
  const found = (folder: string, text: string) =>
    entriesIn(paths, folder, text, table).map((e) => e.path);
  expect(found("", "RED")).toEqual(["materials/red_wall.imaterial"]);
  expect(found("", "t:material")).toEqual([
    "materials/Chrome.imaterial",
    "materials/red_wall.imaterial",
  ]);
  expect(found("", "t:model")).toEqual(["models/props/crate.glb", "models/hero.glb"]);
  expect(found("models", "t:model crate")).toEqual(["models/props/crate.glb"]);
  expect(found("scenes", "red")).toEqual([]);
});
