import { existsSync } from "node:fs";
import { rm } from "node:fs/promises";
import { join } from "node:path";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication } from "playwright";
import { expect, onTestFinished, test } from "vitest";
import { editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";
import { testProject } from "./test/outside-project.ts";

const startRoot = join(process.env.ICICLE_CONFIG_DIR ?? "", "editor", "start");

/** The pids of the Editor's dev server processes, by the main process's own count. */
const serverPids = (editor: ElectronApplication) =>
  editor.evaluate(({ app }) =>
    app
      .getAppMetrics()
      .filter((m) => m.name === "icicle-dev-server")
      .map((m) => m.pid),
  );

const alive = (pid: number) => {
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
};

/** What the main process's replaced error box and quit leave for a test to read. */
type MainState = typeof globalThis & { said: string[]; quits: number; realQuit: unknown };

/** What the main process's native open dialog is asked for; it answers `filePath`. */
async function fakeOpenDialog(editor: ElectronApplication, filePath: string) {
  await editor.evaluate(({ dialog }, filePath) => {
    const asked: unknown[] = [];
    Object.assign(globalThis, { askedDialogs: asked });
    dialog.showOpenDialog = (async (_window: unknown, options: unknown) => {
      asked.push(options);
      return { canceled: false, filePaths: [filePath] };
    }) as typeof dialog.showOpenDialog;
  }, filePath);
  return () => editor.evaluate(() => (globalThis as { askedDialogs?: unknown[] }).askedDialogs);
}

test("without a Project the window shows the start screen, served from an empty directory of the user's", async () => {
  const { editor, page, base } = await launchEditor({ pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  expect(page.url()).toBe(`${base}/__icicle/editor/?start&locale=en-US`);
  await expect
    .poll(() => page.getByRole("button", { name: enUS.start.openProject }).isVisible())
    .toBe(true);
  expect(await page.getByRole("alert").count()).toBe(0);
  expect(existsSync(startRoot)).toBe(true);
  // No App is announced there, so its server writes no Endpoint File, and no tsconfig either.
  expect(existsSync(join(startRoot, ".icicle", "endpoint.json"))).toBe(false);
  expect(existsSync(join(startRoot, ".icicle", "tsconfig.json"))).toBe(false);
});

test("when the start screen's dev server exits unasked, a new one shows the start screen and says so", async () => {
  const { editor, page, base } = await launchEditor({ pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());

  const [pid = 0] = await serverPids(editor);
  process.kill(pid, "SIGKILL");
  await expect
    .poll(() => page.url())
    .toMatch(/\/__icicle\/editor\/\?start&error=server-exited&code=-?\d+&locale=en-US$/);
  const code = Number(new URL(page.url()).searchParams.get("code"));
  await expect
    .poll(() => page.getByRole("alert").textContent())
    .toBe(enUS.start.serverExited({ code }));
  expect(new URL(page.url()).origin).not.toBe(base);
  const pids = await serverPids(editor);
  expect(pids).toHaveLength(1);
  expect(pids).not.toContain(pid);
});

test("a start screen whose dev server keeps exiting unasked is served again three times; the fourth, the Editor says so and quits", async () => {
  const { editor, page } = await launchEditor({ pageQuery: "locale=en-US" });
  await editor.evaluate(({ app, dialog }) => {
    const state = globalThis as MainState;
    Object.assign(state, { said: [], quits: 0, realQuit: app.quit });
    dialog.showErrorBox = ((_title: string, message: string) => {
      state.said.push(message);
    }) as typeof dialog.showErrorBox;
    app.quit = (() => {
      state.quits++;
    }) as typeof app.quit;
  });
  onTestFinished(async () => {
    // Closed as the other tests close it: with the Editor's own quit.
    await editor.evaluate(({ app }) => {
      app.quit = (globalThis as MainState).realQuit as typeof app.quit;
    });
    await editor.close();
  });
  const said = () => editor.evaluate(() => (globalThis as MainState).said);
  const quits = () => editor.evaluate(() => (globalThis as MainState).quits);
  /** Kills the start screen's one dev server, once it serves the start screen, for the next one. */
  const killServer = async () => {
    await expect
      .poll(() => page.getByRole("button", { name: enUS.start.openProject }).isVisible())
      .toBe(true);
    const [pid = 0] = await serverPids(editor);
    const before = new URL(page.url()).origin;
    process.kill(pid, "SIGKILL");
    return { pid, before };
  };

  for (let death = 1; death <= 3; death++) {
    const { pid, before } = await killServer();
    // The page shown stays until the next server has answered and serves it again.
    await expect.poll(() => new URL(page.url()).origin).not.toBe(before);
    await expect
      .poll(async () => {
        const pids = await serverPids(editor);
        return pids.length === 1 && pids[0] !== pid;
      })
      .toBe(true);
  }

  await killServer();
  await expect
    .poll(said)
    .toEqual([expect.stringMatching(/^The start screen's server exited with code -?\d+\.$/)]);
  expect(await quits()).toBe(1);
  await expect.poll(() => serverPids(editor)).toEqual([]);
});

test("Open Project… picks a Project Manifest and opens its Project in the same window, closing the start screen's server", async () => {
  await rm(join(testProject, ".icicle"), { recursive: true, force: true });
  onTestFinished(() => rm(join(testProject, ".icicle"), { recursive: true, force: true }));
  const { editor, page } = await launchEditor({ pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());
  const asked = await fakeOpenDialog(editor, join(testProject, "project.iproject"));
  const [startPid = 0] = await serverPids(editor);

  await page.getByRole("button", { name: enUS.start.openProject }).click();
  await expect.poll(() => editorUi(page).tab(enUS.viewport.title).isVisible()).toBe(true);
  expect(await asked()).toEqual([
    {
      title: enUS.start.pickProjectTitle,
      properties: ["openFile"],
      filters: [{ name: enUS.start.projectFilter, extensions: ["iproject"] }],
    },
  ]);
  const base = new URL(page.url()).origin;
  await expect
    .poll(async () => {
      const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
      return listed.map((l) => l.appId);
    })
    .toContain("edit");
  expect(alive(startPid)).toBe(false);
  expect(await serverPids(editor)).toHaveLength(1);

  // Without a directory, back to the start screen.
  await page.evaluate(() =>
    (
      window as unknown as { icicleShell: { openProject(dir?: string): Promise<void> } }
    ).icicleShell.openProject(undefined),
  );
  await expect.poll(() => new URL(page.url()).search).toBe("?start&locale=en-US");
});

test("the Shell picks a folder, such as where to create a Project", async () => {
  const { editor, page } = await launchEditor({ pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());
  const asked = await fakeOpenDialog(editor, "/home/me/games");

  const picked = await page.evaluate(() =>
    (
      window as unknown as { icicleShell: { pickFolder(text: object): Promise<string> } }
    ).icicleShell.pickFolder({ title: "Where" }),
  );
  expect(picked).toBe("/home/me/games");
  expect(await asked()).toEqual([
    { title: "Where", properties: ["openDirectory", "createDirectory"] },
  ]);
});
