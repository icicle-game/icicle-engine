import { cp, mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { createServer, resolveConfig } from "vite";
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
  ["an older Project Manifest", "project.iproject", 'format = "icicle.project@1"\n'],
  ["a Project Manifest that does not parse", "project.iproject", "format = "],
  ["an icicle.json and no Project Manifest", "icicle.json", "{}"],
])(
  "a build of %s fails, and the dev server warns of it, saying how to migrate",
  async (_, file, text) => {
    const project = await mkdtemp(join(tmpdir(), "icicle-old-"));
    await writeFile(join(project, file), text);
    const config = { root: project, configFile: false as const, plugins: [icicle()] };
    await expect(resolveConfig(config, "build")).rejects.toThrow(/Project Manifest/);
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    await resolveConfig(config, "serve");
    expect(warn).toHaveBeenCalledWith(expect.stringMatching(/icicle migrate/));
    warn.mockRestore();
    await rm(project, { recursive: true });
  },
);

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
