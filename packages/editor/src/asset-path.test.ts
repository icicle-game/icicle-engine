import { expect, test } from "vitest";
import { assetRef, baseName, fileOf, nameOf, parentOf, refPath, splitExt } from "./asset-path.ts";

test("an Asset Ref joins its kind and Asset Path, and gives the path back", () => {
  const ref = assetRef("icicle.mesh", "models/hero.glb#mesh/Body");
  expect(ref).toBe("icicle.mesh:models/hero.glb#mesh/Body");
  expect(refPath(ref)).toBe("models/hero.glb#mesh/Body");
});

test("an Asset Path splits into its source file and its # name, none for a file's own Asset", () => {
  expect([fileOf("models/hero.glb#mesh/Body"), nameOf("models/hero.glb#mesh/Body")]).toEqual([
    "models/hero.glb",
    "mesh/Body",
  ]);
  expect([fileOf("sprites/crate.png"), nameOf("sprites/crate.png")]).toEqual([
    "sprites/crate.png",
    undefined,
  ]);
});

test("a path's last segment and its folder, the root as empty", () => {
  expect([baseName("a/b/c.png"), parentOf("a/b/c.png")]).toEqual(["c.png", "a/b"]);
  expect([baseName("c.png"), parentOf("c.png")]).toEqual(["c.png", ""]);
});

test("a file name splits at its extension's dot; a leading dot starts no extension", () => {
  expect(splitExt("crate.png")).toEqual(["crate", ".png"]);
  expect(splitExt("hero.gltf.glb")).toEqual(["hero.gltf", ".glb"]);
  expect(splitExt("README")).toEqual(["README", ""]);
  expect(splitExt(".gitignore")).toEqual([".gitignore", ""]);
});
