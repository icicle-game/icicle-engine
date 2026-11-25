import { existsSync } from "node:fs";
import { mkdir, mkdtemp, readFile, rm, stat, utimes, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import { createServer, normalizePath, optimizeDeps, type Plugin, resolveConfig } from "vite";
import { expect, onTestFinished, test, vi } from "vitest";
import { engineModule, engineTsconfig } from "./engine-resolve.ts";
import {
  editorPage,
  editorPageUrl,
  prepareProject,
  projectDirState,
  serveProject,
  vitePath,
} from "./server.ts";
import { outsideProject } from "./test/outside-project.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));

test("a directory with a Project Manifest is a Project, one with only icicle.json is old, and one with neither is none", async () => {
  expect(projectDirState(project)).toBe("project");
  const empty = await mkdtemp(join(tmpdir(), "icicle-not-a-project-"));
  onTestFinished(() => rm(empty, { recursive: true, force: true }));
  expect(projectDirState(empty)).toBe("none");
  expect(projectDirState(join(empty, "missing"))).toBe("none");
  await writeFile(join(empty, "icicle.json"), JSON.stringify({ format: "icicle.project@1" }));
  expect(projectDirState(empty)).toBe("old");
});

test("preparing a Project writes the tsconfig its own extends to type its Game against the engine", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-prepare-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  await prepareProject(dir, "unused");
  expect(await readFile(join(dir, ".icicle", "tsconfig.json"), "utf8")).toBe(engineTsconfig());
});

test("the tsconfig is written again only once it differs from the engine's, as after the Editor moved", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-prepare-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  await mkdir(join(dir, ".icicle"));
  const file = join(dir, ".icicle", "tsconfig.json");
  await writeFile(file, '{\n  "extends": "/old/editor/tsconfig.base.json"\n}\n');
  await prepareProject(dir, "unused");
  expect(await readFile(file, "utf8")).toBe(engineTsconfig());

  // An unchanged tsconfig keeps its time, so nothing re-reads it at every open.
  const time = new Date("2020-01-01T00:00:00Z");
  await utimes(file, time, time);
  await prepareProject(dir, "unused");
  expect((await stat(file)).mtime).toEqual(time);
});

test("a tsconfig that cannot be written is warned of once, naming it, and the Project is prepared all the same", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-prepare-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  // A directory stands where the file goes: no user, root included, can write over it.
  const file = join(dir, ".icicle", "tsconfig.json");
  await mkdir(file, { recursive: true });
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  try {
    await expect(prepareProject(dir, "unused")).resolves.toBeUndefined();
    expect(warn.mock.calls.map((args) => args.join(" "))).toEqual([expect.stringContaining(file)]);
  } finally {
    warn.mockRestore();
  }
});

test("the Project's dev server serves the Editor page cross-origin isolated, with its modules", async () => {
  const server = await serveProject(project);
  try {
    const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
    const page = await fetch(`${base}/__icicle/editor/`);
    expect(page.status).toBe(200);
    expect(page.headers.get("cross-origin-opener-policy")).toBe("same-origin");
    expect(page.headers.get("cross-origin-embedder-policy")).toBe("require-corp");
    expect(await page.text()).toContain('src="./main.ts"');
    const main = await fetch(`${base}/__icicle/editor/main.ts`);
    expect(main.status).toBe(200);
    expect(await main.text()).toContain("startEditor");
  } finally {
    await server.close();
  }
});

test("the popout page is a fixed empty page, cross-origin isolated like the Editor page, without Vite's client", async () => {
  const server = await serveProject(project);
  onTestFinished(() => server.close());
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const popout = await fetch(`${base}/__icicle/editor/popout.html`);
  expect(popout.status).toBe(200);
  expect(popout.headers.get("content-type")).toContain("text/html");
  expect(popout.headers.get("cross-origin-opener-policy")).toBe("same-origin");
  expect(popout.headers.get("cross-origin-embedder-policy")).toBe("require-corp");
  expect(await popout.text()).toBe(
    '<!doctype html><html><head><meta charset="utf-8"><title></title></head><body></body></html>',
  );
});

test("a Project without package.json or node_modules gets the Editor page, its Game and the Editor's modules from the Bundled Engine, and no node_modules", {
  timeout: 30_000,
}, async () => {
  const project = await outsideProject();
  const warn = vi.spyOn(console, "warn");
  onTestFinished(() => warn.mockRestore());
  const server = await serveProject(project);
  onTestFinished(() => server.close());
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const get = async (path: string) => {
    const response = await fetch(`${base}${path}`);
    expect(response.status, path).toBe(200);
    return await response.text();
  };

  await get("/__icicle/editor/");
  await get("/__icicle/editor/main.ts");
  const game = await get("/src/game-project.ts");
  const core = /from "(\/@fs\/[^"]+\/packages\/core\/src\/index\.ts)"/.exec(game)?.[1];
  expect(core).toBeDefined();
  await get(core ?? "");
  await get(`/@fs/${vitePath(engineModule("@icicle-engine/editor") as URL).replace(/^\//, "")}`);

  expect(server.config.cacheDir).toBe(join(project, ".icicle", "vite"));
  expect(existsSync(join(project, "node_modules"))).toBe(false);
  // Pre-bundling the Editor's Solid from the Project root would miss it and re-bundle mid-session.
  const warnings = warn.mock.calls.map((args) => args.join(" "));
  expect(warnings.filter((line) => line.includes("Failed to resolve dependency"))).toEqual([]);
});

test("the Game and Editor resolve the same Core when the Project has its own copy", async () => {
  const external = await mkdtemp(join(tmpdir(), "icicle-editor-project-"));
  try {
    const core = join(external, "node_modules", "@icicle-engine", "core");
    const game = join(external, "game.ts");
    await mkdir(core, { recursive: true });
    await writeFile(join(core, "package.json"), '{"exports":"./index.ts"}');
    await writeFile(join(core, "index.ts"), 'export const ComponentKind = "another copy";');
    await writeFile(game, 'export { ComponentKind } from "@icicle-engine/core";');
    const server = await serveProject(external);
    try {
      const resolver = server.environments.client.pluginContainer;
      const id = "@icicle-engine/core";
      const editor = fileURLToPath(new URL("./page/main.ts", import.meta.url));
      const fromEditor = await resolver.resolveId(id, editor);
      const fromGame = await resolver.resolveId(id, game);
      expect(fromEditor).not.toBeNull();
      expect(fromGame?.id).toBe(fromEditor?.id);
    } finally {
      await server.close();
    }
  } finally {
    await rm(external, { recursive: true, force: true });
  }
});

test("the Editor page gets dockview's stylesheet", async () => {
  const server = await serveProject(project);
  onTestFinished(() => server.close());
  const resolver = server.environments.client.pluginContainer;
  const id = (await resolver.resolveId("virtual:dockview.css"))?.id ?? "";
  const css = await resolver.load(id);
  expect(typeof css === "string" ? css : css?.code).toContain(".dv-groupview");
});

test("the Editor's fonts and icons load on a Project outside the engine's workspace", async () => {
  const external = await mkdtemp(join(tmpdir(), "icicle-editor-project-"));
  onTestFinished(() => rm(external, { recursive: true, force: true }));
  const server = await serveProject(external);
  onTestFinished(() => server.close());
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const get = async (path: string) => {
    const response = await fetch(`${base}${path}`);
    expect(response.status, path).toBe(200);
    return response;
  };
  const editor = `/@fs${normalizePath(fileURLToPath(import.meta.resolve("@icicle-engine/editor")))}`;

  const theme = await (await get(editor.replace("editor.tsx", "theme/theme.css?direct"))).text();
  expect(theme).toContain("font-family: 'Inter Variable'");
  expect(theme).toContain("font-family: 'JetBrains Mono Variable'");
  expect(theme).toContain("font-family: 'Noto Sans SC Variable'");
  const font = /url\(([^)]+\.woff2)\)/.exec(theme)?.[1] ?? "";
  expect((await get(font)).headers.get("content-type")).toBe("font/woff2");

  const icons = await (await get(editor.replace("editor.tsx", "theme/icons.ts"))).text();
  const icon = /from "([^"]+\/check\.jsx[^"]*)"/.exec(icons)?.[1] ?? "";
  const compiled = await (await get(icon)).text();
  // Compiled by Solid, not by Vite's own JSX transform, which would call React.
  expect(compiled).not.toContain("react");
  expect(compiled).toContain("solid");
});

test("a cold dev server pre-bundles the Editor page's dependencies, though the page is outside the Project", {
  timeout: 30_000,
}, async () => {
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-editor-deps-"));
  try {
    const config = await resolveConfig(
      {
        root: project,
        configFile: false,
        logLevel: "silent",
        cacheDir,
        plugins: [icicle(), editorPage()],
      },
      "serve",
    );
    const { optimized } = await optimizeDeps(config, true);
    expect(Object.keys(optimized)).toEqual(expect.arrayContaining(["solid-js", "@solidjs/web"]));
  } finally {
    await rm(cacheDir, { recursive: true, force: true });
  }
});

/** A dev server on the test Project with `plugins` after `icicle()`, closed when the test ends. */
async function serve(plugins: (Plugin | Plugin[])[]) {
  const server = await createServer({
    root: project,
    configFile: false,
    logLevel: "silent",
    plugins: [icicle(), ...plugins],
    server: { middlewareMode: true },
  });
  onTestFinished(() => server.close());
  return server;
}

test("the Editor page's compiler leaves the Game module's code as it is", async () => {
  const game = `/@fs${normalizePath(project)}/src/game-project.ts`;
  const without = await (await serve([])).transformRequest(game);
  const withEditor = await (await serve([editorPage()])).transformRequest(game);
  expect(withEditor?.code).toBe(without?.code);
});

test("the Project's own pages are served with nothing of the Editor's added", async () => {
  const html = await readFile(join(project, "host.html"), "utf8");
  const server = await serve([editorPage()]);
  expect(await server.transformIndexHtml("/host.html", html)).not.toContain("solid");
});

test("an Editor page request becomes a /@fs/ URL of the page's file, from a Windows directory too", () => {
  expect(editorPageUrl("/opt/icicle/page/", "")).toBe("/@fs/opt/icicle/page/index.html");
  expect(editorPageUrl("/opt/icicle/page/", "?scene=a")).toBe(
    "/@fs/opt/icicle/page/index.html?scene=a",
  );
  expect(editorPageUrl("/opt/icicle/page/", "main.ts")).toBe("/@fs/opt/icicle/page/main.ts");
  expect(editorPageUrl("C:\\icicle\\page\\", "main.ts")).toBe("/@fs/C:/icicle/page/main.ts");
});

test("an engine module's Vite id is its path with forward slashes, from a Windows install too", () => {
  const linux = new URL("file:///opt/icicle%20editor/resources/app/packages/core/src/index.ts");
  expect(vitePath(linux, false)).toBe(
    "/opt/icicle editor/resources/app/packages/core/src/index.ts",
  );
  const windows = new URL(
    "file:///C:/Program%20Files/icicle%20editor/resources/app/packages/core/src/index.ts",
  );
  expect(vitePath(windows, true)).toBe(
    "C:/Program Files/icicle editor/resources/app/packages/core/src/index.ts",
  );
});

/** A dev server on the test Project keeping the user's files in a new directory, not made yet. */
async function serveUserFiles() {
  const temp = await mkdtemp(join(tmpdir(), "icicle-editor-user-"));
  onTestFinished(() => rm(temp, { recursive: true, force: true }));
  const userDir = join(temp, "config", "editor");
  const server = await serveProject(project, { userDir });
  onTestFinished(() => server.close());
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const at = (name: string) => `${base}/__icicle/editor/user/${name}`;
  return { userDir, base, at };
}

test("a user file is read back as written, made with its directory on first write", async () => {
  const { userDir, at } = await serveUserFiles();
  expect((await fetch(at("settings.toml"))).status).toBe(404);
  const text = 'theme = "light"\n# 注释\n';
  expect((await fetch(at("settings.toml"), { method: "PUT", body: text })).status).toBe(204);
  const read = await fetch(at("settings.toml"));
  expect(read.status).toBe(200);
  expect(read.headers.get("content-type")).toBe("text/plain; charset=utf-8");
  expect(await read.text()).toBe(text);
  expect(await readFile(join(userDir, "settings.toml"), "utf8")).toBe(text);
});

test("only the Editor's own user files are served, and nothing outside their directory", async () => {
  const { userDir, at } = await serveUserFiles();
  for (const name of ["other.toml", "..%2Fsettings.toml", "%2E%2E%2Fx", "settings.toml.tmp"]) {
    expect((await fetch(at(name))).status, name).toBe(404);
    expect((await fetch(at(name), { method: "PUT", body: "a = 1" })).status, name).toBe(404);
  }
  await expect(readFile(join(userDir, "..", "settings.toml"))).rejects.toThrow();
  await expect(readFile(join(userDir, "..", "x"))).rejects.toThrow();
});

test("a user file there but not readable is an error, not a missing file to write over", async () => {
  const { userDir, at } = await serveUserFiles();
  await mkdir(join(userDir, "settings.toml"), { recursive: true });
  expect((await fetch(at("settings.toml"))).status).toBe(500);
});

test("another site's page can neither read nor write the user's files", async () => {
  const { base, at } = await serveUserFiles();
  const headers = { Origin: "http://example.com" };
  expect((await fetch(at("keymap.toml"), { method: "PUT", body: "", headers })).status).toBe(403);
  expect((await fetch(at("keymap.toml"), { headers })).status).toBe(403);
  const own = { Origin: base };
  expect((await fetch(at("keymap.toml"), { method: "PUT", body: "", headers: own })).status).toBe(
    204,
  );
});

test("a user file over 1 MiB is refused and leaves the file as it was", async () => {
  const { at } = await serveUserFiles();
  await fetch(at("layouts.toml"), { method: "PUT", body: "a = 1\n" });
  const big = "#".repeat(1024 * 1024 + 1);
  expect((await fetch(at("layouts.toml"), { method: "PUT", body: big })).status).toBe(413);
  expect(await (await fetch(at("layouts.toml"))).text()).toBe("a = 1\n");
});

test("without a directory of its own, the user's files are in the user's config directory", async () => {
  const config = await mkdtemp(join(tmpdir(), "icicle-config-"));
  onTestFinished(() => rm(config, { recursive: true, force: true }));
  vi.stubEnv("ICICLE_CONFIG_DIR", config);
  onTestFinished(() => void vi.unstubAllEnvs());
  const server = await serveProject(project);
  onTestFinished(() => server.close());
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  await fetch(`${base}/__icicle/editor/user/keymap.toml`, { method: "PUT", body: "[bindings]\n" });
  expect(await readFile(join(config, "editor", "keymap.toml"), "utf8")).toBe("[bindings]\n");
});
