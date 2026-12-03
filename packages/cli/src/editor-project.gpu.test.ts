import { execFile, spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { type Optional, parseToml } from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";

/** Calls `method` on `url` over HTTP, as `icicle rpc` would. */
async function rpc<T = Record<string, unknown>>(
  url: string,
  method: string,
  params: object = {},
): Promise<T> {
  const response = await fetch(url, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result: T; error?: Optional<object> };
  if (error) throw new Error(`${method}: ${JSON.stringify(error)}`);
  return result;
}

test("icicle editor without a Project starts on the Start Screen, makes a Project from the 3D template in a folder, opens it in main and remembers it; closing it leaves only the Editor App", {
  timeout: 180_000,
}, async () => {
  const scratch = fileURLToPath(new URL("../../../.icicle/scratch/", import.meta.url));
  await mkdir(scratch, { recursive: true });
  const dir = await mkdtemp(join(scratch, "editor-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
  const child = spawn(process.execPath, [bin, "editor", "--serve", "--http", "127.0.0.1:0"], {
    env: { ...process.env, ICICLE_CONFIG_DIR: join(dir, "config") },
  });
  onTestFinished(() => void child.kill());
  let stderr = "";
  let url: Optional<string>;
  for await (const chunk of child.stderr) {
    stderr += chunk;
    url = /"url":"([^"]+)"/.exec(stderr)?.[1];
    if (url) break;
  }
  if (!url) throw new Error(`icicle editor exited without serving: ${stderr}`);
  const editor = `${url}/editor`;
  const main = url;
  const apps = async () => (await rpc<{ appId: string }[]>(main, "host.apps")).map((a) => a.appId);
  expect(await rpc(editor, "editor.state")).toMatchObject({ project: null, scene: null });
  expect(await apps()).toEqual(["editor"]);

  const games = join(dir, "games");
  await rpc(editor, "editor.run_command", {
    id: "project.new",
    args: { template: "3d", name: "made", location: games },
  });
  const made = join(games, "made");
  const templates = fileURLToPath(new URL("../../../templates/3d/", import.meta.url));
  expect(await readFile(join(made, "project.icicle"), "utf8")).toBe(
    await readFile(join(templates, "project.icicle"), "utf8"),
  );
  expect(await apps()).toEqual(["editor", "main"]);
  const saved = await rpc<{ scene: { entities: unknown[] } }>(main, "scene.save");
  expect(saved.scene.entities.length).toBeGreaterThan(0);
  expect(await rpc(editor, "editor.state")).toMatchObject({
    project: { path: made, name: "made" },
    scene: { path: "assets/scenes/main.scene", dirty: false },
  });
  const recent = parseToml(await readFile(join(dir, "config", "editor", "recent.toml"), "utf8"));
  expect(recent).toMatchObject({ projects: [{ path: made }] });

  const publishedOut = join(dir, "published");
  const webPublished = await rpc<{
    result: { target: string; outputDir: string; entry: string; bakedAssets: number };
  }>(editor, "editor.run_command", {
    id: "project.publish",
    args: { target: "web", outDir: publishedOut, name: "made-web" },
  });
  expect(webPublished.result).toMatchObject({
    target: "web",
    outputDir: join(publishedOut, "made-web-web"),
    entry: join(publishedOut, "made-web-web", "index.html"),
  });
  expect(webPublished.result.bakedAssets).toBeGreaterThan(0);
  expect(await readFile(webPublished.result.entry, "utf8")).toContain("<title>made-web</title>");

  const desktopPublished = await rpc<{
    result: { target: string; outputDir: string; entry: string; bakedAssets: number };
  }>(editor, "editor.run_command", {
    id: "project.publish",
    args: { target: "desktop", outDir: publishedOut, name: "made-app" },
  });
  expect(desktopPublished.result.target).toBe("desktop");
  expect(desktopPublished.result.bakedAssets).toBeGreaterThan(0);
  const { stdout: runOut } = await promisify(execFile)(
    desktopPublished.result.entry,
    ["--headless", "--adapter", "software", "--frames", "2", "--dt", "0.1"],
    {
      cwd: dir,
      env: {
        PATH: "/usr/bin:/bin",
        SystemRoot: process.env.SystemRoot,
        ...(process.env.VK_ADD_DRIVER_FILES && {
          VK_ADD_DRIVER_FILES: process.env.VK_ADD_DRIVER_FILES,
        }),
        ...(process.env.VK_DRIVER_FILES && { VK_DRIVER_FILES: process.env.VK_DRIVER_FILES }),
        ...(process.env.VK_ICD_FILENAMES && { VK_ICD_FILENAMES: process.env.VK_ICD_FILENAMES }),
      },
    },
  );
  expect(JSON.parse(runOut)).toMatchObject({
    ok: true,
    host: "desktop",
    adapter: "software",
    frames: 2,
    presentedFrames: 2,
  });

  await rpc(editor, "editor.run_command", { id: "project.close" });
  expect(await apps()).toEqual(["editor"]);
  expect((await rpc(editor, "editor.state")).project).toBe(null);
});
