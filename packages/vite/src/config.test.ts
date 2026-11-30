import { cp, mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { build, createServer, resolveConfig } from "vite";
import { expect, test, vi } from "vitest";
import { icicle } from "./index.ts";

test("the dev server serves jolt-physics as it is, not pre-bundled, so it finds its Wasm and pthread script beside itself", async () => {
  const config = await resolveConfig({ configFile: false, plugins: [icicle()] }, "serve");
  expect(config.optimizeDeps.exclude).toContain("jolt-physics");
});

const root = fileURLToPath(new URL(".", import.meta.url));

test("the dev server does not watch .icicle, so writing the Import Cache sets off no file change", async () => {
  const config = await resolveConfig({ root, configFile: false, plugins: [icicle()] }, "serve");
  expect(config.server.watch?.ignored).toContain("**/.icicle/**");
});

test("each Project root keeps its own pre-bundled dependencies under .icicle, so dev servers for two roots in one repository do not replace each other's, and a Project without dependencies gets no node_modules", async () => {
  const config = await resolveConfig({ root, configFile: false, plugins: [icicle()] }, "serve");
  expect(config.cacheDir).toBe(join(root, ".icicle", "vite"));
});

test.each([
  ["an invalid Project Manifest", 'format = "icicle.project@2"\n'],
  ["a Project Manifest that does not parse", "format = "],
])("a build of %s fails, and the dev server warns of it", async (_, text) => {
  const project = await mkdtemp(join(tmpdir(), "icicle-bad-"));
  await writeFile(join(project, "project.icicle"), text);
  const config = { root: project, configFile: false as const, plugins: [icicle()] };
  await expect(resolveConfig(config, "build")).rejects.toThrow(/Project Manifest/);
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  await resolveConfig(config, "serve");
  expect(warn).toHaveBeenCalledWith(expect.stringMatching(/project\.icicle" is not valid/));
  warn.mockRestore();
  await rm(project, { recursive: true });
});

test("a build finds the Game by its Asset Id and tells in its Asset Manifest which chunk it is", async () => {
  const project = await mkdtemp(join(tmpdir(), "icicle-build-"));
  const files = {
    "project.icicle": `format = "icicle.project@2"\ngame = "icicle.script:gaama1aaaa"\nassets = "assets"\ncode = "src"\n`,
    "index.html": '<script type="module" src="/page.js"></script>\n',
    "page.js": "console.log(1);\n",
    "src/app/main.ts": 'import { name } from "../lib.ts";\nexport default { name };\n',
    "src/app/main.ts.uid": 'id = "gaama1aaaa"\n',
    "src/lib.ts": 'export const name = "the-game";\n',
  };
  for (const [path, text] of Object.entries(files)) {
    await mkdir(join(project, path, ".."), { recursive: true });
    await writeFile(join(project, path), text);
  }
  const config = {
    root: project,
    configFile: false as const,
    logLevel: "silent" as const,
    plugins: [icicle()],
  };
  await build(config);
  const { game, ...rest } = JSON.parse(
    await readFile(join(project, "dist/baked/manifest.json"), "utf8"),
  );
  expect(rest).toEqual({ format: "icicle.assetManifest@1", assets: {}, ids: {} });
  expect(await readFile(join(project, "dist", game), "utf8")).toContain("the-game");

  await rm(join(project, "src/app/main.ts.uid"));
  await expect(build(config)).rejects.toThrow(
    'The Game "icicle.script:gaama1aaaa" of project.icicle names no file, or several.',
  );
  // It was the copy a session saw last.
  const uid = 'id = "gaama1aaaa"\n';
  await writeFile(join(project, "src/app/main.ts.uid"), uid);
  await writeFile(join(project, "src/lib.ts.uid"), uid);
  await expect(build(config)).rejects.toThrow("names no file, or several.");
  await mkdir(join(project, ".icicle/cache"), { recursive: true });
  const seen = { gaama1aaaa: "src/app/main.ts" };
  await writeFile(join(project, ".icicle/cache/asset-ids.json"), JSON.stringify(seen));
  await build(config);
  await rm(project, { recursive: true });
});

test.each([
  ["a Project ships no Wasm of the Importers, which run only on sources it does not ship", true],
  ["a page of no Project, which has no Baked Data, ships the Wasm of the Importers", false],
])("a build of %s", async (_, isProject) => {
  const project = await mkdtemp(join(tmpdir(), "icicle-build-"));
  const importers = fileURLToPath(new URL("../../importers/src/index.ts", import.meta.url));
  const files = {
    "index.html": '<script type="module" src="/page.js"></script>\n',
    "page.js":
      'import("./game.js"); new Worker(new URL("./worker.js", import.meta.url), { type: "module" });\n',
    "game.js": `import { ImportersPlugin } from ${JSON.stringify(importers)}; console.log(ImportersPlugin, new URL("./own.wasm", import.meta.url));\n`,
    "worker.js": 'import "./game.js";\n',
    // Not the Importers': the Game's own stays, and is too large to be inlined.
    "own.wasm": "x".repeat(8192),
    ...(isProject && {
      "project.icicle":
        'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n',
    }),
  };
  for (const [path, text] of Object.entries(files)) await writeFile(join(project, path), text);
  await build({ root: project, configFile: false, logLevel: "silent", plugins: [icicle()] });
  const built = await readdir(join(project, "dist"), { recursive: true });
  const code = await Promise.all(
    built.filter((f) => f.endsWith(".js")).map((f) => readFile(join(project, "dist", f), "utf8")),
  );
  expect(code.join("")).toContain("icicle.importers");
  const wasm = built.flatMap((f) => /(icicle-import|own)-[^/]*\.wasm$/.exec(f)?.[1] ?? []).sort();
  expect(wasm).toEqual(isProject ? ["own"] : ["icicle-import", "own"]);
  await rm(project, { recursive: true });
});

test("a cacheDir the config gives stays as it is", async () => {
  const cacheDir = join(tmpdir(), "icicle-cache");
  const config = await resolveConfig(
    { root, cacheDir, configFile: false, plugins: [icicle()] },
    "serve",
  );
  expect(config.cacheDir).toBe(cacheDir);
});

test("every example's tsconfig.json transforms cleanly under Vite when copied outside the repository", async () => {
  const examplesDir = fileURLToPath(new URL("../../../examples", import.meta.url));
  const entries = await readdir(examplesDir, { withFileTypes: true });
  const temp = await mkdtemp(join(tmpdir(), "icicle-example-tsconfig-"));
  try {
    for (const entry of entries) {
      if (!entry.isDirectory()) continue;
      const src = join(examplesDir, entry.name);
      const dest = join(temp, entry.name);
      await cp(join(src, "tsconfig.json"), join(dest, "tsconfig.json"));
      const json = JSON.parse(await readFile(join(dest, "tsconfig.json"), "utf8")) as {
        extends?: string;
        references?: unknown[];
      };
      expect(json.extends, entry.name).toBeUndefined();
      expect(json.references, entry.name).toBeUndefined();
      await mkdir(join(dest, "src"), { recursive: true });
      await writeFile(join(dest, "src", "check.ts"), "export const ok: number = 1;\n");
      const server = await createServer({
        root: dest,
        configFile: false,
        logLevel: "silent",
        plugins: [icicle()],
      });
      try {
        const result = await server.transformRequest("/src/check.ts");
        expect(result?.code, entry.name).toContain("export const ok = 1");
      } finally {
        await server.close();
      }
    }
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});
