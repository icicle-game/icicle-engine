import { readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Optional } from "@icicle-engine/core";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const keymap = join(process.env.ICICLE_CONFIG_DIR as string, "editor", "keymap.toml");

let editor: Optional<ElectronApplication>;
let page: Page;
let ui: EditorUi;

async function launch() {
  ({ editor, page } = await launchEditor({ project }));
  ui = editorUi(page);
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
}

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

afterAll(async () => {
  await editor?.close();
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
