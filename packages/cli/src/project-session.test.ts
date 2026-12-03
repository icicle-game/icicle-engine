import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { createInspectionClient, type Optional } from "@icicle-engine/core";
import { type AppHost, createAppHost } from "@icicle-engine/host-node";
import { afterEach, expect, onTestFinished, test } from "vitest";
import { projectSession, shippedTemplates, startTemplates } from "./project-session.ts";

const scratchRoot = fileURLToPath(new URL("../../../.icicle/scratch/", import.meta.url));

/** A new folder in the repository's scratch folder, removed after the test. */
async function scratch(): Promise<string> {
  await mkdir(scratchRoot, { recursive: true });
  const dir = await mkdtemp(join(scratchRoot, "project-session-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

/** Template roots holding `plain`: a Project whose Game is a plain module, needing no GPU. */
async function templateRoot(): Promise<string> {
  const root = await scratch();
  const plain = join(root, "plain");
  await mkdir(join(plain, "assets"), { recursive: true });
  await writeFile(join(plain, "game.js"), 'export default { name: "plain", build() {} };\n');
  await writeFile(
    join(plain, "project.icicle"),
    'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n',
  );
  return root;
}

let host: Optional<AppHost>;
afterEach(async () => {
  await host?.close();
  host = undefined;
});

test("the Start Screen offers the shipped templates, 3D and 2D first, then the examples in a fixed order", async () => {
  expect(await startTemplates(shippedTemplates)).toEqual([
    "3d",
    "2d",
    "virtual-geometry",
    "realtime-gi",
    "particles",
    "showcase",
    "crowd",
    "orrery",
    "swarm",
    "physics-pile",
  ]);
});

test("create copies a template into Location / Name, open starts main in it and close drops main again", async () => {
  const roots = await templateRoot();
  const location = await scratch();
  host = await createAppHost({ mode: "edit" });
  const session = projectSession(host, roots, ["plain"]);

  const path = await session.create({ template: "plain", name: "my-game", location });
  expect(path).toBe(join(location, "my-game"));
  expect(await readFile(join(location, "my-game", "game.js"), "utf8")).toContain("plain");
  expect(await session.create({ template: "plain", name: "my-game", location })).toBeUndefined();

  const opened = await session.open(path as string);
  expect(opened.path).toBe(path);
  expect(host.apps().map((a) => [a.appId, a.mode])).toEqual([["main", "edit"]]);
  await opened.layout?.write("kept");
  expect(await readFile(join(location, "my-game", ".icicle/editor/layout.toml"), "utf8")).toBe(
    "kept",
  );

  await session.close();
  expect(host.apps()).toEqual([]);
  expect(host.project).toBeUndefined();
});

test("open writes the .icicle/tsconfig.json a Project's own tsconfig.json extends, typing its Game against the engine", async () => {
  const roots = await templateRoot();
  host = await createAppHost({ mode: "edit" });
  const session = projectSession(host, roots, ["plain"]);
  const path = (await session.create({
    template: "plain",
    name: "typed",
    location: await scratch(),
  })) as string;
  await session.open(path);
  const { compilerOptions } = JSON.parse(
    await readFile(join(path, ".icicle/tsconfig.json"), "utf8"),
  );
  expect(compilerOptions.noEmit).toBe(true);
  expect(compilerOptions.paths["@icicle-engine/core"]).toEqual([
    fileURLToPath(new URL("../../core/src/index.ts", import.meta.url)),
  ]);
});

test("open of a folder that is no Project fails and keeps the Project open", async () => {
  const roots = await templateRoot();
  const location = await scratch();
  host = await createAppHost({ mode: "edit" });
  const session = projectSession(host, roots, ["plain"]);
  const path = (await session.create({ template: "plain", name: "a", location })) as string;
  await session.open(path);
  await expect(session.open(location)).rejects.toMatchObject({ kind: "icicle.invalid_input" });
  expect(host.project?.root).toBe(path);
  expect(host.apps().map((a) => a.appId)).toEqual(["main"]);
});

test("exists tells which paths are folders still; browse lists a folder's folders and the one above, ~ being home", async () => {
  const roots = await templateRoot();
  const home = await scratch();
  await mkdir(join(home, "games", "b"), { recursive: true });
  await mkdir(join(home, "games", "a"), { recursive: true });
  await mkdir(join(home, "games", ".hidden"), { recursive: true });
  await writeFile(join(home, "games", "notes.txt"), "");
  host = await createAppHost({ mode: "edit" });
  const session = projectSession(host, roots, ["plain"], home);
  expect(await session.exists([join(home, "games"), join(home, "gone")])).toEqual([true, false]);
  expect(await session.browse("~/games")).toEqual({
    parent: home,
    folders: [join(home, "games", "a"), join(home, "games", "b")],
  });
  expect((await session.browse("/")).parent).toBeUndefined();
  expect(await session.create({ template: "plain", name: "c", location: "~/games" })).toBe(
    join(home, "games", "c"),
  );
});

test("projectSession.publish publishes the open Project for Web and fails when no Project is open", async () => {
  const location = await scratch();
  host = await createAppHost({ mode: "edit" });
  const session = projectSession(host, shippedTemplates, ["3d"]);
  await expect(
    session.publish?.({ target: "web", outDir: join(location, "out") }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state" });

  const path = (await session.create({ template: "3d", name: "pub", location })) as string;
  await session.open(path);
  const out = join(location, "release");
  const result = await session.publish?.({ target: "web", outDir: out, name: "pub-game" });
  expect(result).toMatchObject({
    target: "web",
    outputDir: join(out, "pub-game-web"),
    entry: join(out, "pub-game-web", "index.html"),
  });
  expect(result?.bakedAssets).toBeGreaterThan(0);
}, 120_000);

test("host.open_project and host.close_project manage the Host's Project over JSON-RPC", async () => {
  const roots = await templateRoot();
  const location = await scratch();
  host = await createAppHost({ mode: "edit" });
  const session = projectSession(host, roots, ["plain"], undefined, { reveal: false });
  expect(session.revealPath).toBeUndefined();

  const restricted = projectSession(host, roots, ["plain"]);
  await expect(restricted.revealPath?.("/tmp")).rejects.toMatchObject({ kind: "icicle.forbidden" });

  const path = (await session.create({ template: "plain", name: "rpc-proj", location })) as string;
  const client = createInspectionClient(host.connect("main"));

  const info = await client.call("host.open_project", { path });
  expect(info.game).toBe("icicle.script:game.js");
  expect(host.apps().map((a) => a.appId)).toEqual(["main"]);

  // Opening a non-project fails and keeps the existing Project open.
  await expect(client.call("host.open_project", { path: location })).rejects.toMatchObject({
    kind: "icicle.invalid_input",
  });
  expect(host.project?.root).toBe(path);

  expect(await client.call("host.close_project", {})).toBeNull();
  expect(host.apps()).toEqual([]);
  expect(host.project).toBeUndefined();
});
