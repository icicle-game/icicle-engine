import { rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { clipped } from "@icicle-engine/editor/clipped";
import { zhCN } from "@icicle-engine/editor/messages/zh-CN";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));

let server: ViteDevServer;
let editor: ElectronApplication;
let page: Page;
let ui: EditorUi;

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  server = await serveProject(project);
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/?locale=zh-CN`],
    env: { ...process.env, ICICLE_EDITOR_PROJECT: project },
  });
  page = await editor.firstWindow();
  ui = editorUi(page);
});

afterAll(async () => {
  await editor?.close();
  await server?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

test("with ?locale=zh-CN the Editor shows its zh-CN messages in the bundled CJK font, none cut off, and says the page is in Chinese", async () => {
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
  await ui.select("camera");
  await ui.assetRow("models/tri.glb").click();
  await expect.poll(() => ui.assetFile().count()).toBeGreaterThan(0);

  expect(await page.evaluate(() => document.documentElement.lang)).toBe("zh-CN");
  await expect(
    page
      .getByRole("menubar")
      .getByRole("menuitem", { name: zhCN.shell.menuFile, exact: true })
      .count(),
  ).resolves.toBe(1);
  expect(await page.getByRole("tree").getAttribute("aria-label")).toBe(zhCN.tree.title);
  const faces = await page.evaluate(
    async () => (await document.fonts.load('12px "Noto Sans SC Variable"', "文件")).length,
  );
  expect(faces).toBeGreaterThan(0);
  expect(await page.locator("body").evaluate(clipped)).toEqual([]);
});
