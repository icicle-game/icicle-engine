import { expect, test } from "vitest";
import { parseProjectManifest } from "./project.ts";

const manifest = {
  format: "icicle.project@1",
  game: "src/game.ts",
  assets: "assets",
  startScene: "assets/scenes/main.scene.json",
  settings: { pixelsPerUnit: 100 },
};

test("a Project Manifest names the Game module, asset root, start Scene and settings", () => {
  expect(parseProjectManifest(manifest)).toEqual(manifest);
  const { startScene: _, settings: __, ...bare } = manifest;
  expect(parseProjectManifest(bare)).toEqual(bare);
});

test.each([
  [{ ...manifest, format: "icicle.project@2" }, "format"],
  [{ ...manifest, game: undefined }, "game"],
  [{ ...manifest, assets: 3 }, "assets"],
  [{ ...manifest, game: "/abs/game.ts" }, "game"],
  [{ ...manifest, startScene: "../outside.scene.json" }, "startScene"],
  [{ ...manifest, extra: true }, "extra"],
])("an invalid Project Manifest fails with icicle.invalid_input at the bad field", (json, path) => {
  expect(() => parseProjectManifest(json)).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_input", path }),
  );
});
