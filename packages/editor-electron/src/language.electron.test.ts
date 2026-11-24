import { readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import { zhCN } from "@icicle-engine/editor/messages/zh-CN";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));
const settings = join(process.env.ICICLE_CONFIG_DIR as string, "editor", "settings.toml");

let server: ViteDevServer;
let editor: ElectronApplication | undefined;
let page: Page;
let ui: EditorUi;

/** The Editor with no `?locale=`, on a system in en-US. */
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

const menuBarItem = (name: string) =>
  page.getByRole("menubar").getByRole("menuitem", { name, exact: true });

test("Language: 简体中文 turns the Editor Chinese at once and keeps it so after a restart", async () => {
  await launch();
  expect(await menuBarItem(enUS.shell.menuFile).count()).toBe(1);
  await page.evaluate(() => Object.assign(window, { notReloaded: true }));

  await ui.menu(enUS.shell.menuView, enUS.commands.languageZhCN);
  await expect.poll(() => menuBarItem(zhCN.shell.menuFile).count()).toBe(1);
  expect(await page.evaluate(() => document.documentElement.lang)).toBe("zh-CN");
  expect(await page.evaluate(() => "notReloaded" in window)).toBe(true);
  await expect.poll(() => readFile(settings, "utf8")).toBe('locale = "zh-CN"\n');

  await editor?.close();
  await launch();
  expect(await menuBarItem(zhCN.shell.menuFile).count()).toBe(1);
  expect(await page.evaluate(() => document.documentElement.lang)).toBe("zh-CN");
});
