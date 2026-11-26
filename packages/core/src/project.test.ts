import { expect, test } from "vitest";
import { parseProjectManifest, projectManifestOf, projectText } from "./project.ts";
import { startScenePath } from "./protocol-client.ts";

const manifest = {
  format: "icicle.project@2" as const,
  game: "src/game.ts",
  assets: "assets",
  startScene: "icicle.scene:scenes/main.iscene",
  settings: { pixelsPerUnit: 100 },
};

test("a Project Manifest names the Game module, asset root, start Scene and settings", () => {
  expect(parseProjectManifest(manifest)).toEqual(manifest);
  const { startScene: _, settings: __, ...bare } = manifest;
  expect(parseProjectManifest(bare)).toEqual(bare);
});

test.each([
  [{ ...manifest, format: "icicle.project@3" }, "format"],
  [{ ...manifest, game: undefined }, "game"],
  [{ ...manifest, assets: 3 }, "assets"],
  [{ ...manifest, game: "/abs/game.ts" }, "game"],
  [{ ...manifest, startScene: "assets/scenes/main.iscene" }, "startScene"],
  [{ ...manifest, startScene: "icicle.material:scenes/main.iscene" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:models/hero.glb#scene" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:scenes/main.iscene#a" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:scenes/main.scene.json" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:../outside.iscene" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:/abs.iscene" }, "startScene"],
  [{ ...manifest, extra: true }, "extra"],
])("an invalid Project Manifest fails with icicle.invalid_input at the bad field", (json, path) => {
  expect(() => parseProjectManifest(json)).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_input", path }),
  );
});

test("a Project Manifest in the older format fails with icicle.invalid_input naming icicle migrate", () => {
  const old = { ...manifest, format: "icicle.project@1", startScene: "assets/scenes/main.iscene" };
  expect(() => parseProjectManifest(old)).toThrow(
    expect.objectContaining({
      kind: "icicle.invalid_input",
      path: "format",
      message:
        'Project Manifest format "icicle.project@1" is older than this engine\'s; convert the Project with `icicle migrate <dir>`.',
    }),
  );
});

test("the start Scene's Project path is its Asset Path under the asset root", () => {
  expect(startScenePath(manifest)).toBe("assets/scenes/main.iscene");
  const { startScene: _, ...none } = manifest;
  expect(startScenePath(none)).toBeUndefined();
});

test("a Project Manifest is written as canonical TOML and read back from it", () => {
  const text = projectText(manifest);
  expect(text).toBe(
    [
      'format = "icicle.project@2"',
      'game = "src/game.ts"',
      'assets = "assets"',
      'startScene = "icicle.scene:scenes/main.iscene"',
      "",
      "[settings]",
      "pixelsPerUnit = 100",
      "",
    ].join("\n"),
  );
  expect(projectManifestOf(text)).toEqual(manifest);
});

test("a Project Manifest that is not TOML fails with icicle.invalid_input at its line and column", () => {
  expect(() => projectManifestOf('format = "icicle.project@2"\ngame = \n')).toThrow(
    expect.objectContaining({
      kind: "icicle.invalid_input",
      message: expect.stringMatching(/^Invalid Project Manifest: line 2, column \d+: /),
    }),
  );
});

test("a Project Manifest read from TOML is checked like one read from JSON", () => {
  expect(() => projectManifestOf('format = "icicle.project@2"\n')).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_input", path: "game" }),
  );
});
