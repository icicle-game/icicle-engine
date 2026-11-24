import { readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));
const keymap = join(process.env.ICICLE_CONFIG_DIR as string, "editor", "keymap.toml");

let server: ViteDevServer;
let editor: ElectronApplication | undefined;
let page: Page;
let ui: EditorUi;

async function launch() {
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/`],
    env: { ...process.env, ICICLE_EDITOR_PROJECT: project },
  });
  page = await editor.firstWindow();
  ui = editorUi(page);
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
}

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  server = await serveProject(project);
});

afterAll(async () => {
  await editor?.close();
  await server?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

test("a shortcut recorded in Keyboard Shortcuts is kept in keymap.toml and works after a restart", async () => {
  await launch();
  await ui.menu(enUS.shell.menuView, enUS.commands.viewShowPanelKeymap);
  const stats = enUS.commands.viewStats;
  await ui
    .keymapRow(stats)
    .getByRole("button", { name: enUS.keymap.add({ title: stats }) })
    .click();
  await page.keyboard.press("Control+Alt+KeyK");
  await expect.poll(() => ui.keymapRow(stats).getByText("Ctrl+Alt+K").count()).toBe(1);
  await expect
    .poll(() => readFile(keymap, "utf8").catch(() => ""))
    .toBe('[bindings]\n"view.stats" = [ "Mod+Alt+K" ]\n');

  await editor?.close();
  await launch();
  expect(await ui.stats().count()).toBe(0);
  await ui.treeRow("camera").click();
  await page.keyboard.press("Control+Alt+KeyK");
  await expect.poll(() => ui.stats().count()).toBe(1);
});
