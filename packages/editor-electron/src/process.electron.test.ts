import { execFile } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { promisify } from "node:util";
import { enUS } from "@icicle-engine/editor/messages";
import { parse } from "smol-toml";
import { expect, onTestFinished, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { launchEditor } from "./test/launch-editor.ts";
import { testProject } from "./test/outside-project.ts";

const run = promisify(execFile);
const endpointFile = join(testProject, ".icicle", "endpoint.json");

/** The pids of the Editor's dev server processes, by the main process's own count. */
const serverPids = (editor: Awaited<ReturnType<typeof launchEditor>>["editor"]) =>
  editor.evaluate(({ app }) =>
    app
      .getAppMetrics()
      .filter((m) => m.name === "icicle-dev-server")
      .map((m) => m.pid),
  );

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
  expect(parse(await readFile(file, "utf8"))).toEqual({ projects: [testProject] });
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
