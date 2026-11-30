import { expect, test } from "vitest";
import { NotFoundError } from "./asset.ts";
import {
  openProject,
  parseProjectManifest,
  projectManifestOf,
  projectText,
  readScene,
} from "./project.ts";

const manifest = {
  format: "icicle.project@2" as const,
  game: "icicle.script:src/game.ts",
  assets: "assets",
  code: "src",
  startScene: "icicle.scene:assets/scenes/main.scene.toml",
  settings: { pixelsPerUnit: 100 },
};

test("a Project Manifest names the Game, the directories of assets and code, the start Scene and settings", () => {
  expect(parseProjectManifest(manifest)).toEqual(manifest);
  const { startScene: _, settings: __, ...bare } = manifest;
  expect(parseProjectManifest(bare)).toEqual(bare);
});

test.each([
  [{ ...manifest, format: "icicle.project@3" }, "format"],
  [{ ...manifest, game: undefined }, "game"],
  [{ ...manifest, assets: 3 }, "assets"],
  [{ ...manifest, assets: "." }, "assets"],
  [{ ...manifest, assets: "./assets" }, "assets"],
  [{ ...manifest, assets: "assets/" }, "assets"],
  [{ ...manifest, assets: "../assets" }, "assets"],
  [{ ...manifest, assets: "@assets" }, "assets"],
  [{ ...manifest, code: undefined }, "code"],
  [{ ...manifest, code: "." }, "code"],
  [{ ...manifest, code: "/src" }, "code"],
  [{ ...manifest, code: "assets" }, "code"],
  [{ ...manifest, code: "assets/src" }, "code"],
  [{ ...manifest, code: "src", assets: "src/assets" }, "code"],
  [{ ...manifest, game: "src/game.ts" }, "game"],
  [{ ...manifest, game: "icicle.script:/abs/game.ts" }, "game"],
  [{ ...manifest, game: "icicle.script:../game.ts" }, "game"],
  [{ ...manifest, game: "icicle.script:src/game.toml" }, "game"],
  [{ ...manifest, game: "icicle.scene:gaama1aaaa" }, "game"],
  [{ ...manifest, startScene: "assets/scenes/main.scene.toml" }, "startScene"],
  [{ ...manifest, startScene: "icicle.material:scenes/main.scene.toml" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:models/hero.glb#scene" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:scenes/main.scene.toml#a" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:scenes/main.scene.json" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:../outside.scene.toml" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:/abs.scene.toml" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:scenes/.scene.toml" }, "startScene"],
  [{ ...manifest, startScene: "icicle.scene:scenes/main.toml" }, "startScene"],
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
      'format = "icicle.project@2"',
      'game = "icicle.script:src/game.ts"',
      'assets = "assets"',
      'code = "src"',
      'startScene = "icicle.scene:assets/scenes/main.scene.toml"',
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
const assetManifest = (assets: Record<string, string>, ids: Record<string, string> = {}) =>
  JSON.stringify({ format: "icicle.assetManifest@1", assets, ids });

test("an opened Project that is not baked keeps its Scene files", async () => {
  const opened = await openProject("/p", filesOf({ "icicle.toml": projectText(manifest) }));
  expect(opened).toMatchObject({ root: "/p", manifest, baked: false });
  expect(opened.sceneFile("assets/scenes/main.scene.toml")).toBe("assets/scenes/main.scene.toml");
});

test("every Scene of a baked Project is the baked file", async () => {
  const files = {
    "icicle.toml": projectText({ ...manifest, assets: "game/assets" }),
    "baked/manifest.json": assetManifest({
      "game/assets/scenes/main.scene.toml": "aa.bin",
      "game/assets/scenes/other.scene.toml": "bb.bin",
    }),
  };
  const opened = await openProject("/p", filesOf(files));
  expect(opened).toMatchObject({ baked: true });
  expect(opened.sceneFile("game/assets/scenes/main.scene.toml")).toBe("baked/aa.bin");
  expect(opened.sceneFile("./game/x/../assets//scenes/other.scene.toml")).toBe("baked/bb.bin");
  for (const kept of [
    "game/assets/scenes/new.scene.toml",
    "scenes/main.scene.toml",
    "toString",
    "../game/assets/scenes/main.scene.toml",
    "/game/assets/scenes/main.scene.toml",
  ]) {
    expect(opened.sceneFile(kept)).toBe(kept);
  }
  // Its own directories given instead, such as to bake it again.
  const source = await openProject("/p", filesOf(files), { baked: false });
  expect(source).toMatchObject({ baked: false });
  expect(source.sceneFile("game/assets/scenes/main.scene.toml")).toBe(
    "game/assets/scenes/main.scene.toml",
  );
});

test("the start Scene is found by its Asset Id where its file is, and one no one file has is told of when it is needed", async () => {
  const id = "k7m2qx9rtv";
  const files = {
    "icicle.toml": projectText({ ...manifest, startScene: `icicle.scene:${id}` }),
  };
  const ids = (held: [string, string][]) => (dirs: readonly string[]) =>
    dirs.join() === "assets,src" ? held : Promise.reject(new Error(dirs.join()));
  const moved = await openProject("/p", filesOf(files), {
    ids: ids([
      ["assets/a.scene.toml", "a111111111"],
      ["assets/levels/one.scene.toml", id],
    ]),
  });
  expect(await moved.startScene()).toBe("assets/levels/one.scene.toml");
  expect(await moved.info()).toEqual({
    ...moved.manifest,
    gamePath: "src/game.ts",
    startScenePath: "assets/levels/one.scene.toml",
  });
  const baked = await openProject(
    "/p",
    filesOf({
      ...files,
      "baked/manifest.json": assetManifest(
        { "assets/x.scene.toml": "aa.bin" },
        { "assets/x.scene.toml": id },
      ),
    }),
  );
  expect(await baked.startScene()).toBe("assets/x.scene.toml");
  expect(baked.sceneFile((await baked.startScene()) as string)).toBe("baked/aa.bin");
  for (const held of [
    [],
    [
      ["assets/a.scene.toml", id],
      ["assets/b.scene.toml", id],
    ],
  ] as [string, string][][]) {
    const lost = await openProject("/p", filesOf(files), { ids: ids(held) });
    expect(await lost.info()).not.toHaveProperty("startScenePath");
    await expect(lost.startScene()).rejects.toThrow(
      expect.objectContaining({
        kind: "icicle.invalid_input",
        message: expect.stringContaining(`icicle.scene:${id}`),
      }),
    );
  }
  const { startScene: _, ...none } = manifest;
  const without = await openProject("/p", filesOf({ "icicle.toml": projectText(none) }));
  expect(await without.startScene()).toBeUndefined();
  const byPath = await openProject("/p", filesOf({ "icicle.toml": projectText(manifest) }));
  expect(await byPath.startScene()).toBe("assets/scenes/main.scene.toml");
});

test("the Game is found by its Asset Id where its file is, in a build where its chunk is, and after its id is lost where it last was", async () => {
  const id = "gaama1aaaa";
  const files = { "icicle.toml": projectText({ ...manifest, game: `icicle.script:${id}` }) };
  let held: [string, string][] = [["src/game.ts", id]];
  const opened = await openProject("/p", filesOf(files), { ids: () => held });
  expect(await opened.game()).toBe("src/game.ts");
  held = [["src/app/main.ts", id]];
  expect(await opened.game()).toBe("src/app/main.ts");
  expect((await opened.info()).gamePath).toBe("src/app/main.ts");

  const built = await openProject(
    "/p",
    filesOf({
      ...files,
      "baked/manifest.json": JSON.stringify({
        ...JSON.parse(assetManifest({})),
        game: "chunks/game-1.js",
      }),
    }),
    { ids: () => Promise.reject(new Error("no files")) },
  );
  expect(await built.game()).toBe("chunks/game-1.js");

  const seen = { ...files, ".icicle/cache/asset-ids.json": JSON.stringify({ [id]: "src/old.ts" }) };
  const lost = await openProject("/p", filesOf(seen), { ids: () => [] });
  expect(await lost.game()).toBe("src/old.ts");
  // Two files that have it are told of, whatever the cache says.
  const twice = await openProject("/p", filesOf(seen), {
    ids: () => [
      ["src/a.ts", id],
      ["src/old.ts", id],
    ],
  });
  await expect(twice.game()).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: `The Game "icicle.script:${id}" names no file: no one file has that Asset Id.`,
  });
  expect(await twice.info()).not.toHaveProperty("gamePath");
});

test("a Project without a readable Project Manifest or Asset Manifest fails with icicle.invalid_input naming the file", async () => {
  await expect(openProject("/p", filesOf({}))).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining("/p/icicle.toml"),
    hint: "A Project directory holds icicle.toml.",
  });
  const bad = { "icicle.toml": projectText(manifest), "baked/manifest.json": "{" };
  await expect(openProject("http://h/p/", filesOf(bad))).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining('"http://h/p/baked/manifest.json"'),
    hint: expect.stringContaining("icicle bake"),
  });
  // A baked/ that cannot be read is no Project without one.
  const down = (path: string) =>
    path === "icicle.toml" ? filesOf(bad)(path) : Promise.reject(new Error("EACCES"));
  await expect(openProject("/p", down)).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining("EACCES"),
  });
});

test("a Scene file that is not there fails with icicle.unknown_name at scene, and one that cannot be read or parsed with icicle.invalid_params", async () => {
  expect(await readScene("a.scene.toml", async () => 'format = "icicle.scene@1"\n')).toEqual({
    format: "icicle.scene@1",
  });
  await expect(
    readScene("a.scene.toml", () => Promise.reject(new NotFoundError("gone"))),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "scene" });
  for (const read of [async () => "format = \n", () => Promise.reject(new Error("gone"))]) {
    await expect(readScene("a.scene.toml", read)).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "scene",
      message: expect.stringContaining('"a.scene.toml"'),
    });
  }
});
