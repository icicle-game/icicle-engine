import { expect, test } from "vitest";
import { TextureTable } from "./texture-table.ts";

test("each texture gets one stable Texture Handle, and 0 stays free to mean no texture", () => {
  const textures = new TextureTable();

  const rocks = textures.handleOf("icicle.texture:rocks.png");
  const grass = textures.handleOf("icicle.texture:grass.png");
  textures.place("icicle.texture:rocks.png", { group: 2, layer: 5, sampler: "linear-repeat" });
  textures.place("icicle.texture:moss.png", { group: 0, layer: 1, sampler: "nearest-clamp" });

  expect([rocks, grass]).toEqual([1, 2]);
  expect(textures.handleOf("icicle.texture:moss.png")).toBe(3);
  expect(textures.handleOf("icicle.texture:rocks.png")).toBe(rocks);
  expect(textures.handleOf("icicle.texture:grass.png")).toBe(grass);
});
