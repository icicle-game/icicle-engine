import { existsSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication } from "playwright";
import { expect, onTestFinished, test } from "vitest";
import { editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";
import { outsideProject } from "./test/outside-project.ts";

const shown = { mode: "edit", status: "running" };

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

/** POSTs one JSON-RPC call to the Relay at `base`, the way an agent outside the Editor would. */
async function relayCall(
  base: string,
  path: string,
  method: string,
  params: object = {},
): Promise<unknown> {
  const response = await fetch(`${base}${path}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result?: unknown; error?: unknown };
  if (error) throw new Error(JSON.stringify(error));
  return result;
}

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

test("Close Project flushes recovery before returning to the start screen, and reopening recovers the unsaved change", async () => {
  const project = await outsideProject();
  const { editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-US" });
  onTestFinished(() => editor.close());
  const ui = editorUi(page);
  await expect.poll(ui.appShown).toEqual(shown);
  await expect.poll(ui.unsaved).toBe("false");

  await relayCall(base, "/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "unsaved-crate",
  });
  await expect.poll(ui.unsaved).toBe("true");

  // Run immediately, well before the 2 s recovery delay elapses.
  await ui.menu(enUS.shell.menuFile, enUS.commands.projectClose);
  await expect.poll(() => new URL(page.url()).search).toBe("?start&locale=en-US");
  const recovery = await readFile(
    join(project, ".icicle", "editor", "recovery", "main.iscene"),
    "utf8",
  );
  expect(recovery).toContain("unsaved-crate");

  await page.evaluate(
    (dir) =>
      (
        window as unknown as { icicleShell: { openProject(dir?: string): Promise<void> } }
      ).icicleShell.openProject(dir),
    project,
  );
  await expect.poll(() => new URL(page.url()).search).toBe("?locale=en-US");
  await expect.poll(ui.appShown).toEqual(shown);
  await expect.poll(() => ui.treeRow("unsaved-crate").count()).toBe(1);
  await expect.poll(ui.unsaved).toBe("true");
});

test("Open Project… opens another Project in the same window and closes the previous dev server", async () => {
  const first = await outsideProject();
  const second = await outsideProject();
  const {
    editor,
    page,
    base: firstBase,
  } = await launchEditor({
    project: first,
    pageQuery: "locale=en-US",
  });
  onTestFinished(() => editor.close());
  const ui = editorUi(page);
  await expect.poll(ui.appShown).toEqual(shown);

  const [firstPid = 0] = await serverPids(editor);
  const asked = await fakeOpenDialog(editor, join(second, "project.iproject"));

  await ui.menu(enUS.shell.menuFile, enUS.commands.projectOpen);
  await expect.poll(() => new URL(page.url()).origin).not.toBe(firstBase);
  await expect.poll(ui.appShown).toEqual(shown);
  expect(await asked()).toEqual([
    {
      title: enUS.start.pickProjectTitle,
      properties: ["openFile"],
      filters: [{ name: enUS.start.projectFilter, extensions: ["iproject"] }],
    },
  ]);
  expect(alive(firstPid)).toBe(false);
  const pids = await serverPids(editor);
  expect(pids).toHaveLength(1);
  expect(pids).not.toContain(firstPid);
  expect(existsSync(join(first, ".icicle", "endpoint.json"))).toBe(false);
  await expect.poll(() => existsSync(join(second, ".icicle", "endpoint.json"))).toBe(true);
});
