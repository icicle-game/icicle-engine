import { expect, test } from "vitest";
import { NotFoundError } from "./asset.ts";
import {
  openProject,
  parseProjectManifest,
  projectManifestOf,
  projectText,
  readScene,
} from "./project.ts";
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

/** Reads the files of a Project held in memory. */
const filesOf = (files: Record<string, string>) => async (path: string) => {
  const text = files[path];
  if (text === undefined) throw new NotFoundError(`No file "${path}".`);
  return text;
};
const assetManifest = (assets: Record<string, string>) =>
  JSON.stringify({ format: "icicle.assetManifest@1", assets });

test("an opened Project that is not baked keeps its asset root and its Scene files", async () => {
  const opened = await openProject("/p", filesOf({ "project.iproject": projectText(manifest) }));
  expect(opened).toMatchObject({ root: "/p", manifest, assets: "assets", baked: false });
  expect(opened.sceneFile("assets/scenes/main.iscene")).toBe("assets/scenes/main.iscene");
});

test("a baked Project has baked/ for its asset root, and every Scene under its own asset root is the baked file", async () => {
  const files = {
    "project.iproject": projectText({ ...manifest, assets: "./game/assets/" }),
    "baked/manifest.json": assetManifest({
      "scenes/main.iscene": "aa.bin",
      "scenes/other.iscene": "bb.bin",
    }),
  };
  const opened = await openProject("/p", filesOf(files));
  expect(opened).toMatchObject({ assets: "baked", baked: true });
  expect(opened.sceneFile("game/assets/scenes/main.iscene")).toBe("baked/aa.bin");
  expect(opened.sceneFile("./game/x/../assets//scenes/other.iscene")).toBe("baked/bb.bin");
  for (const kept of [
    "game/assets/scenes/new.iscene",
    "scenes/main.iscene",
    "game/assets/toString",
    "../game/assets/scenes/main.iscene",
    "/game/assets/scenes/main.iscene",
  ]) {
    expect(opened.sceneFile(kept)).toBe(kept);
  }
  // Its own asset root given instead, such as to bake it again.
  const source = await openProject("/p", filesOf(files), { baked: false });
  expect(source).toMatchObject({ assets: "./game/assets/", baked: false });
  expect(source.sceneFile("game/assets/scenes/main.iscene")).toBe("game/assets/scenes/main.iscene");
});

test("a Project without a readable Project Manifest or Asset Manifest fails with icicle.invalid_input naming the file", async () => {
  await expect(openProject("/p", filesOf({}))).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining("/p/project.iproject"),
    hint: expect.stringContaining("icicle migrate"),
  });
  const bad = { "project.iproject": projectText(manifest), "baked/manifest.json": "{" };
  await expect(openProject("http://h/p/", filesOf(bad))).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining('"http://h/p/baked/manifest.json"'),
    hint: expect.stringContaining("icicle bake"),
  });
  // A baked/ that cannot be read is no Project without one.
  const down = (path: string) =>
    path === "project.iproject" ? filesOf(bad)(path) : Promise.reject(new Error("EACCES"));
  await expect(openProject("/p", down)).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining("EACCES"),
  });
});

test("a Scene file that is not there fails with icicle.unknown_name at scene, and one that cannot be read or parsed with icicle.invalid_params", async () => {
  expect(await readScene("a.iscene", async () => 'format = "icicle.scene@1"\n')).toEqual({
    format: "icicle.scene@1",
  });
  await expect(
    readScene("a.iscene", () => Promise.reject(new NotFoundError("gone"))),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "scene" });
  for (const read of [async () => "format = \n", () => Promise.reject(new Error("gone"))]) {
    await expect(readScene("a.iscene", read)).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "scene",
      message: expect.stringContaining('"a.iscene"'),
    });
  }
});
