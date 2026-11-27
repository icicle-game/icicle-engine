import { execFile } from "node:child_process";
import { existsSync } from "node:fs";
import { cp, mkdir, mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { enUS } from "@icicle-engine/editor/messages";
import { parse } from "smol-toml";
import { expect, onTestFinished, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";
import { outsideProject, testProject } from "./test/outside-project.ts";

const run = promisify(execFile);
const endpointFile = join(testProject, ".icicle", "endpoint.json");
const repository = fileURLToPath(new URL("../../../", import.meta.url));
const shown = { mode: "edit", status: "running" };

/** The pids of the Editor's dev server processes, by the main process's own count. */
const serverPids = (editor: Awaited<ReturnType<typeof launchEditor>>["editor"]) =>
  editor.evaluate(({ app }) =>
    app
      .getAppMetrics()
      .filter((m) => m.name === "icicle-dev-server")
      .map((m) => m.pid),
  );

test("a new Project from a Project Template opens in the Editor with the tsconfig its own extends, which opening it again leaves as it is", async () => {
  const project = await mkdtemp(join(tmpdir(), "icicle-new-project-"));
  onTestFinished(() => rm(project, { recursive: true, force: true }));
  await cp(join(repository, "templates", "3d"), project, { recursive: true });
  const file = join(project, ".icicle", "tsconfig.json");

  const first = await launchEditor({ project, pageQuery: "locale=en-US" });
  onTestFinished(() => first.editor.close());
  // Written before the page loads: its dev server refuses a Game whose tsconfig extends a missing file.
  const written = await stat(file);
  const generated = JSON.parse(await readFile(file, "utf8"));
  expect(generated.extends).toBeUndefined();
  expect(generated.compilerOptions.paths["@icicle-engine/core"]).toEqual([
    join(repository, "packages", "core", "src", "index.ts").replaceAll("\\", "/"),
  ]);
  await expect.poll(() => editorUi(first.page).appShown(), { timeout: 60_000 }).toEqual(shown);
  await first.editor.close();

  const again = await launchEditor({ project, pageQuery: "locale=en-US" });
  onTestFinished(() => again.editor.close());
  expect((await stat(file)).mtimeMs).toBe(written.mtimeMs);
});

test("a Project whose tsconfig cannot be written opens all the same, with one warning from its dev server", async () => {
  const project = await outsideProject();
  const file = join(project, ".icicle", "tsconfig.json");
  // A directory stands where the file goes: no user, root included, can write over it.
  await mkdir(file, { recursive: true });

  // The Shell opens the Project later, so the output of its dev server can be read as it starts.
  const { editor, page } = await launchEditor({ pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());
  const output: string[] = [];
  editor.process().stderr?.on("data", (chunk: Buffer) => output.push(chunk.toString()));
  await page.evaluate((dir: string) => {
    const shell = (window as unknown as { icicleShell: { openProject(dir?: string): unknown } })
      .icicleShell;
    shell.openProject(dir);
  }, project);
  await expect.poll(() => editorUi(page).appShown(), { timeout: 60_000 }).toEqual(shown);

  const warnings = () =>
    output
      .join("")
      .split("\n")
      .filter((line) => line.includes(file));
  await expect.poll(warnings).toEqual([expect.stringContaining("could not write")]);
});

test("the Editor serves the Project from a utility process of its own, and its Endpoint File goes when it closes", async () => {
  await rm(join(testProject, ".icicle"), { recursive: true, force: true });
  const { editor, base } = await launchEditor({ project: testProject, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  const [pid, ...more] = await serverPids(editor);
  expect(more).toEqual([]);
  // The process listening on the dev server's port is that utility process, not a Node of its own.
  const { stdout } = await run("ss", ["-ltnpH", `sport = :${new URL(base).port}`]);
  expect(stdout).toContain(`pid=${pid},`);

  // Written once the page has announced its Apps.
  await expect.poll(() => existsSync(endpointFile), { timeout: 60_000 }).toBe(true);
  await editor.close();
  expect(existsSync(endpointFile)).toBe(false);
});

test("a Project the Editor opens goes first among the recent Projects, kept in the user's config directory", async () => {
  const { editor } = await launchEditor({ project: testProject, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  const file = join(process.env.ICICLE_CONFIG_DIR ?? "", "editor", "recent.toml");
  await expect.poll(() => existsSync(file)).toBe(true);
  const { projects } = parse(await readFile(file, "utf8")) as { projects: string[] };
  expect(projects[0]).toBe(testProject);
  expect(projects.filter((path) => path === testProject)).toHaveLength(1);
});

test("the start screen's empty directory, which is no Project, is not among the recent Projects", async () => {
  const config = await mkdtemp(join(tmpdir(), "icicle-config-"));
  onTestFinished(() => rm(config, { recursive: true, force: true }));
  const { editor } = await launchEditor({ configDir: config, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  expect(existsSync(join(config, "editor", "start"))).toBe(true);
  expect(existsSync(join(config, "editor", "recent.toml"))).toBe(false);
});

test("the main process turns on Vulkan, joined to the features Playwright gives, and Dawn's unrounded GPU timestamps, joined to the Dawn features turned off on its command line", async () => {
  const { editor } = await launchEditor({
    args: [...electronTestArgs(), "--disable-dawn-features=disallow_unsafe_apis"],
  });
  onTestFinished(() => editor.close());
  const [features = "", dawn] = await editor.evaluate(({ app }) => [
    app.commandLine.getSwitchValue("enable-features"),
    app.commandLine.getSwitchValue("disable-dawn-features"),
  ]);
  expect(features.split(",")).toContain("Vulkan");
  expect(features.split(",").length).toBeGreaterThan(1);
  expect(dawn).toBe("disallow_unsafe_apis,timestamp_quantization");
});

test("a directory that is no Project opens the start screen, which says so, and no dev server on it", async () => {
  const empty = await mkdtemp(join(tmpdir(), "icicle-not-a-project-"));
  onTestFinished(() => rm(empty, { recursive: true, force: true }));
  const { editor, page, base } = await launchEditor({ project: empty, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  expect(page.url()).toBe(
    `${base}/__icicle/editor/?start&error=not-a-project&path=${encodeURIComponent(empty)}&locale=en-US`,
  );
  await expect
    .poll(() => page.getByRole("alert").textContent())
    .toBe(enUS.start.notAProject({ path: empty }));
  // The start screen's server serves an empty directory in the user's config directory.
  expect(existsSync(join(process.env.ICICLE_CONFIG_DIR ?? "", "editor", "start"))).toBe(true);
  expect(existsSync(join(empty, ".icicle"))).toBe(false);
});

test("a directory whose Project is in the older format opens the start screen, which says so, and no dev server on it", async () => {
  const old = await mkdtemp(join(tmpdir(), "icicle-old-project-"));
  onTestFinished(() => rm(old, { recursive: true, force: true }));
  await writeFile(join(old, "icicle.json"), JSON.stringify({ format: "icicle.project@1" }));
  const { editor, page, base } = await launchEditor({ project: old, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  expect(page.url()).toBe(
    `${base}/__icicle/editor/?start&error=old-project&path=${encodeURIComponent(old)}&locale=en-US`,
  );
  await expect
    .poll(() => page.getByRole("alert").textContent())
    .toBe(enUS.start.oldProject({ path: old }));
  expect(existsSync(join(old, ".icicle"))).toBe(false);
});

test("when the Project's dev server exits unasked, the window goes back to the start screen and says so", async () => {
  const { editor, page } = await launchEditor({ project: testProject, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());
  // The Endpoint File a killed server leaves.
  onTestFinished(() => rm(join(testProject, ".icicle"), { recursive: true, force: true }));

  const [pid] = await serverPids(editor);
  process.kill(pid ?? 0, "SIGKILL");
  await expect
    .poll(() => page.url())
    .toMatch(/\/__icicle\/editor\/\?start&error=server-exited&code=-?\d+&locale=en-US$/);
  const code = Number(new URL(page.url()).searchParams.get("code"));
  await expect
    .poll(() => page.getByRole("alert").textContent())
    .toBe(enUS.start.serverExited({ code }));
});
