import { expect, test } from "vitest";
import { assetText, baseName, fileOf, folderOf, refPath } from "./paths.ts";

test("a path's base name is its last file or folder, of an Asset Path or a system path", () => {
  expect(baseName("models/hero.glb")).toBe("hero.glb");
  expect(baseName("C:\\work\\my-game\\")).toBe("my-game");
  // A system path may hold a #, which starts no sub-Asset's name there.
  expect(baseName("/home/u/C#/my-game")).toBe("my-game");
  expect(baseName("/home/u/notes #2.txt")).toBe("notes #2.txt");
  expect(baseName("/")).toBe("/");
});

test("an Asset Path has a folder and a file, and a reference an Asset Path", () => {
  expect(folderOf("models/props/crate.glb")).toBe("models/props");
  expect(folderOf("crate.glb")).toBe("");
  expect(fileOf("models/hero.glb#mesh/Body")).toBe("models/hero.glb");
  expect(fileOf("models/hero.glb")).toBe("models/hero.glb");
  expect(refPath("icicle.mesh:models/hero.glb#mesh/Body")).toBe("models/hero.glb#mesh/Body");
});

test("an Asset Path reads as its file's name, then its sub-Asset's", () => {
  expect(assetText("models/cube.glb#mesh/Cube")).toBe("cube.glb › Cube");
  expect(assetText("models/cube.glb#scene")).toBe("cube.glb › scene");
  expect(assetText("ui/moss.png")).toBe("moss.png");
});
