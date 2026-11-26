import { existsSync } from "node:fs";
import { mkdir, mkdtemp, readdir, readFile, rm, stat, utimes, writeFile } from "node:fs/promises";
import { homedir, tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import { parse } from "smol-toml";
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
import { tree } from "./test/tree.ts";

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
  const { userDir } = await userFiles();
  const dir = await mkdtemp(join(tmpdir(), "icicle-prepare-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  await prepareProject(dir, userDir);
  expect(await readFile(join(dir, ".icicle", "tsconfig.json"), "utf8")).toBe(engineTsconfig());
});

test("the tsconfig is written again only once it differs from the engine's, as after the Editor moved", async () => {
  const { userDir } = await userFiles();
  const dir = await mkdtemp(join(tmpdir(), "icicle-prepare-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  await mkdir(join(dir, ".icicle"));
  const file = join(dir, ".icicle", "tsconfig.json");
  await writeFile(file, '{\n  "extends": "/old/editor/tsconfig.base.json"\n}\n');
  await prepareProject(dir, userDir);
  expect(await readFile(file, "utf8")).toBe(engineTsconfig());

  // An unchanged tsconfig keeps its time, so nothing re-reads it at every open.
  const time = new Date("2020-01-01T00:00:00Z");
  await utimes(file, time, time);
  await prepareProject(dir, userDir);
  expect((await stat(file)).mtime).toEqual(time);
});

test("a tsconfig that cannot be written is warned of once, naming it, and the Project is prepared all the same", async () => {
  const { userDir } = await userFiles();
  const dir = await mkdtemp(join(tmpdir(), "icicle-prepare-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  // A directory stands where the file goes: no user, root included, can write over it.
  const file = join(dir, ".icicle", "tsconfig.json");
  await mkdir(file, { recursive: true });
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  try {
    await expect(prepareProject(dir, userDir)).resolves.toBeUndefined();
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

/** The user's file of the Projects opened lately, `projects` with the latest first. */
async function recentFile(userDir: string, projects: readonly string[]) {
  await mkdir(userDir, { recursive: true });
  await writeFile(
    join(userDir, "recent.toml"),
    `projects = [${projects.map((p) => JSON.stringify(p)).join(", ")}]\n`,
  );
}

test("the recent Projects come back with what each of their directories holds, and where a new one goes by default", async () => {
  const { userDir, base } = await serveUserFiles();
  const games = await mkdtemp(join(tmpdir(), "icicle-games-"));
  onTestFinished(() => rm(games, { recursive: true, force: true }));
  const current = join(games, "space-race");
  const old = join(games, "old-demo");
  const gone = join(games, "gone");
  await mkdir(current);
  await writeFile(join(current, "project.iproject"), "");
  await mkdir(old);
  await writeFile(join(old, "icicle.json"), "{}");
  await recentFile(userDir, [current, old, gone]);

  const response = await fetch(`${base}/__icicle/editor/recent`);
  expect(response.status).toBe(200);
  expect(response.headers.get("content-type")).toBe("application/json");
  expect(await response.json()).toEqual({
    projects: [
      { path: current, name: "space-race", state: "project" },
      { path: old, name: "old-demo", state: "old" },
      { path: gone, name: "gone", state: "none" },
    ],
    parent: games,
  });
});

test("without recent Projects there are none, and a new one goes in the home directory", async () => {
  const { base } = await serveUserFiles();
  const response = await fetch(`${base}/__icicle/editor/recent`);
  expect(response.status).toBe(200);
  expect(await response.json()).toEqual({ projects: [], parent: homedir() });
});

test("a recent Project is forgotten, from the list and from the file; one that is not listed changes nothing", async () => {
  const { userDir, base } = await serveUserFiles();
  const [first, second, third] = ["/home/me/a", "/home/me/b", "/home/me/c"];
  await recentFile(userDir, [first, second, third]);
  const forget = (path: string) =>
    fetch(`${base}/__icicle/editor/recent?path=${encodeURIComponent(path)}`, {
      method: "DELETE",
    });

  expect((await forget(second)).status).toBe(204);
  expect((await forget("/home/me/nowhere")).status).toBe(204);
  expect(parse(await readFile(join(userDir, "recent.toml"), "utf8"))).toEqual({
    projects: [first, third],
  });
  const listed: { projects: { path: string }[] } = await (
    await fetch(`${base}/__icicle/editor/recent`)
  ).json();
  expect(listed.projects.map((p) => p.path)).toEqual([first, third]);
});

test("a recent Projects file that lists no paths reads as none, is said once a request, and is left as it is", async () => {
  const { userDir, base } = await serveUserFiles();
  const file = join(userDir, "recent.toml");
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  onTestFinished(() => warn.mockRestore());
  await mkdir(userDir, { recursive: true });
  for (const text of [
    "projects = [\n",
    "[other]\nx = 1\n",
    'projects = "a"\n',
    "projects = [1]\n",
    'projects = ["/a", 2]\n',
  ]) {
    await writeFile(file, text);
    const said = warn.mock.calls.length;

    expect(await (await fetch(`${base}/__icicle/editor/recent`)).json()).toEqual({
      projects: [],
      parent: homedir(),
    });
    const forgotten = await fetch(`${base}/__icicle/editor/recent?path=%2Fa`, {
      method: "DELETE",
    });
    expect(forgotten.status).toBe(204);
    expect(await readFile(file, "utf8")).toBe(text);
    expect(warn.mock.calls.slice(said).map((args) => args.join(" "))).toEqual([
      expect.stringContaining(file),
      expect.stringContaining(file),
    ]);
  }
});

test("a recent Projects file that lists more than the Editor keeps reads as the ten it keeps, and is left as it is", async () => {
  const { userDir, base } = await serveUserFiles();
  const all = Array.from({ length: 13 }, (_, i) => `/home/me/p${i + 1}`);
  await recentFile(userDir, all);
  const file = join(userDir, "recent.toml");
  const text = await readFile(file, "utf8");

  const listed: { projects: { path: string }[] } = await (
    await fetch(`${base}/__icicle/editor/recent`)
  ).json();
  expect(listed.projects.map((p) => p.path)).toEqual(all.slice(0, 10));
  expect(await readFile(file, "utf8")).toBe(text);
});

/** A dev server on the test Project, and a new directory to create Projects in. */
async function serveCreating() {
  const served = await serveUserFiles();
  const where = await mkdtemp(join(tmpdir(), "icicle-games-"));
  onTestFinished(() => rm(where, { recursive: true, force: true }));
  return { ...served, where };
}

const create = (base: string, body: unknown, init?: RequestInit) =>
  fetch(`${base}/__icicle/editor/new-project`, {
    method: "POST",
    body: JSON.stringify(body),
    ...init,
  });

test("a new Project is created where the page asks, from the template it names, and the server says where", async () => {
  const { base, where } = await serveCreating();

  const response = await create(base, { parent: where, name: "demo", template: "2d" });
  expect(response.status).toBe(201);
  expect(response.headers.get("content-type")).toBe("application/json");
  expect(await response.json()).toEqual({ dir: join(where, "demo") });
  expect(await tree(join(where, "demo"))).toEqual(
    await tree(fileURLToPath(new URL("../../../templates/2d/", import.meta.url))),
  );
});

test("the four reasons a new Project is refused come back as 400, each by name, and make nothing", async () => {
  const { base, where } = await serveCreating();
  await mkdir(join(where, "full"));
  await writeFile(join(where, "full", "mine.txt"), "mine");
  const refused: [unknown, string][] = [
    [{ parent: where, name: "demo", template: "3D" }, "bad-template"],
    [{ parent: where, name: "bad/name", template: "3d" }, "bad-name"],
    [{ parent: join(where, "missing"), name: "demo", template: "3d" }, "bad-parent"],
    [{ parent: where, name: "full", template: "3d" }, "exists"],
  ];

  for (const [body, error] of refused) {
    const response = await create(base, body);
    expect(response.status, error).toBe(400);
    expect(await response.json(), error).toEqual({ error });
  }
  expect(await readdir(where)).toEqual(["full"]);
});

test("a body that is no request for a new Project is a 400 as well, and makes nothing", async () => {
  const { base, where } = await serveCreating();
  const bodies = ["", "not json", "[]", "{}", "null", '{"parent": 1, "name": 2, "template": 3}'];
  for (const body of bodies) {
    const response = await fetch(`${base}/__icicle/editor/new-project`, {
      method: "POST",
      body,
    });
    expect(response.status, body).toBe(400);
  }
  expect(await readdir(where)).toEqual([]);
});

test("a new Project the system keeps from being made is a 500, with the system's message", async () => {
  const { base, where } = await serveCreating();
  await writeFile(join(where, "demo"), "a file where the folder should go");

  const response = await create(base, { parent: where, name: "demo", template: "3d" });
  expect(response.status).toBe(500);
  expect(await response.json()).toEqual({
    error: "failed",
    message: expect.stringContaining("EEXIST"),
  });
});

test("another site's page can neither list nor forget the recent Projects, nor create one", async () => {
  const { userDir, base, where } = await serveCreating();
  await recentFile(userDir, ["/home/me/a"]);
  const text = await readFile(join(userDir, "recent.toml"), "utf8");
  const headers = { Origin: "http://example.com" };

  const asked = [
    await fetch(`${base}/__icicle/editor/recent`, { headers }),
    await fetch(`${base}/__icicle/editor/recent?path=%2Fhome%2Fme%2Fa`, {
      method: "DELETE",
      headers,
    }),
    await create(base, { parent: where, name: "demo", template: "3d" }, { headers }),
  ];
  expect(asked.map((response) => response.status)).toEqual([403, 403, 403]);
  expect(await readFile(join(userDir, "recent.toml"), "utf8")).toBe(text);
  expect(await readdir(where)).toEqual([]);
  expect(
    (await fetch(`${base}/__icicle/editor/recent`, { headers: { Origin: base } })).status,
  ).toBe(200);
});

test("a new Project request over 1 MiB is refused, and makes nothing", async () => {
  const { base, where } = await serveCreating();
  const response = await create(base, {
    parent: where,
    name: "x".repeat(1024 * 1024 + 1),
    template: "3d",
  });
  expect(response.status).toBe(413);
  expect(await readdir(where)).toEqual([]);
});

test("the recent Projects are only listed or forgotten, and a new Project only asked for", async () => {
  const { base } = await serveCreating();
  const put = await fetch(`${base}/__icicle/editor/recent`, { method: "PUT", body: "a = 1" });
  expect(put.status).toBe(405);
  const got = await fetch(`${base}/__icicle/editor/new-project`);
  expect(got.status).toBe(405);
});

/** A new directory of the user's Editor files, with the recent Projects it lists; both go when the test ends. */
async function userFiles() {
  const temp = await mkdtemp(join(tmpdir(), "icicle-editor-user-"));
  onTestFinished(() => rm(temp, { recursive: true, force: true }));
  const userDir = join(temp, "editor");
  const file = join(userDir, "recent.toml");
  const listed = async () =>
    (parse(await readFile(file, "utf8")) as { projects: string[] }).projects;
  return { userDir, file, listed };
}

/** A new directory to open as a Project, gone when the test ends. */
async function projectDir() {
  const dir = await mkdtemp(join(tmpdir(), "icicle-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("a Project the Editor opens goes first among the ten recent Projects kept, and one opened again is listed once, first", async () => {
  const { userDir, listed } = await userFiles();
  const games = await mkdtemp(join(tmpdir(), "icicle-games-"));
  onTestFinished(() => rm(games, { recursive: true, force: true }));
  const at = (name: string) => join(games, name);

  for (let i = 1; i <= 12; i++) {
    await mkdir(at(`p${i}`));
    await prepareProject(at(`p${i}`), userDir);
  }
  expect(await listed()).toEqual(
    ["p12", "p11", "p10", "p9", "p8", "p7", "p6", "p5", "p4", "p3"].map(at),
  );

  // The fifth, opened again by another spelling of its path.
  await prepareProject(`${games}/./p5/`, userDir);
  expect(await listed()).toEqual(
    ["p5", "p12", "p11", "p10", "p9", "p8", "p7", "p6", "p4", "p3"].map(at),
  );
});

test("opening a Project leaves a recent Projects file that is no list of paths as it is, and says so once", async () => {
  const { userDir, file } = await userFiles();
  await mkdir(userDir, { recursive: true });
  const text = "projects = [\n";
  await writeFile(file, text);
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  onTestFinished(() => warn.mockRestore());

  await prepareProject(await projectDir(), userDir);
  expect(await readFile(file, "utf8")).toBe(text);
  expect(warn.mock.calls.map((args) => args.join(" "))).toEqual([expect.stringContaining(file)]);
});

test("a Project the Editor opens opens all the same when its recent Projects cannot be written, and it is said once", async () => {
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  onTestFinished(() => warn.mockRestore());
  const temp = await mkdtemp(join(tmpdir(), "icicle-editor-user-"));
  onTestFinished(() => rm(temp, { recursive: true, force: true }));
  await writeFile(join(temp, "file"), "");
  // No directory can be made inside a file.
  const userDir = join(temp, "file", "editor");

  await expect(prepareProject(await projectDir(), userDir)).resolves.toBeUndefined();
  expect(warn).toHaveBeenCalledTimes(1);
  expect(existsSync(join(userDir, "recent.toml"))).toBe(false);
});
