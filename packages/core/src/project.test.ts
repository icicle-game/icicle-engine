import { expect, test } from "vitest";
import { parseProjectManifest, projectManifestOf, projectText } from "./project.ts";

const manifest = {
  format: "icicle.project@1" as const,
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

test("a Project Manifest is written as canonical TOML and read back from it", () => {
  const text = projectText(manifest);
  expect(text).toBe(
    [
      'format = "icicle.project@1"',
      'game = "src/game.ts"',
      'assets = "assets"',
      'startScene = "assets/scenes/main.scene.json"',
      "",
      "[settings]",
      "pixelsPerUnit = 100",
      "",
    ].join("\n"),
  );
  expect(projectManifestOf(text)).toEqual(manifest);
});

test("a Project Manifest that is not TOML fails with icicle.invalid_input at its line and column", () => {
  expect(() => projectManifestOf('format = "icicle.project@1"\ngame = \n')).toThrow(
    expect.objectContaining({
      kind: "icicle.invalid_input",
      message: expect.stringMatching(/^Invalid Project Manifest: line 2, column \d+: /),
    }),
  );
});

test("a Project Manifest read from TOML is checked like one read from JSON", () => {
  expect(() => projectManifestOf('format = "icicle.project@1"\n')).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_input", path: "game" }),
  );
});
