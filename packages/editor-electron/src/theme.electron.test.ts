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
const settings = join(process.env.ICICLE_CONFIG_DIR as string, "editor", "settings.toml");

let server: ViteDevServer;
let editor: ElectronApplication | undefined;
let page: Page;
let ui: EditorUi;

async function launch() {
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/`],
    env: { ...process.env, ICICLE_EDITOR_PROJECT: project },
    // Playwright emulates a light OS otherwise: the Shell's theme sets it here.
    colorScheme: null,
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

const prefersLight = () => page.evaluate(() => matchMedia("(prefers-color-scheme: light)").matches);
const panelBackground = () =>
  page.locator("[data-panel=tree]").evaluate((e) => getComputedStyle(e).backgroundColor);

test("Light Theme turns the Editor and the Shell light, as they stay after a restart; the Shell ignores a theme it doesn't know", async () => {
  await launch();
  expect(await prefersLight()).toBe(false);
  expect(await panelBackground()).toBe("rgb(28, 28, 28)");

  await ui.menu(enUS.shell.menuView, enUS.commands.themeLight);
  await expect.poll(prefersLight).toBe(true);
  expect(await page.evaluate(() => document.documentElement.dataset.theme)).toBe("light");
  expect(await panelBackground()).toBe("rgb(245, 245, 245)");
  await expect.poll(() => readFile(settings, "utf8")).toBe('theme = "light"\n');

  // A listener added after the main process's own hears the message after it.
  await editor?.evaluate(({ ipcMain, nativeTheme }) => {
    Object.assign(globalThis, {
      heard: new Promise((resolve) =>
        ipcMain.once("icicle-editor:set-theme", () => resolve(nativeTheme.themeSource)),
      ),
    });
  });
  await page.evaluate(() =>
    (window as { icicleShell?: { setTheme(t: string): void } }).icicleShell?.setTheme("blue"),
  );
  expect(await editor?.evaluate(() => (globalThis as { heard?: unknown }).heard)).toBe("light");

  await editor?.close();
  await launch();
  await expect.poll(prefersLight).toBe(true);
  expect(await panelBackground()).toBe("rgb(245, 245, 245)");
});
