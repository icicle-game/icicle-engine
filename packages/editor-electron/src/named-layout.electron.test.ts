import { readFile } from "node:fs/promises";
import { join } from "node:path";
import type { Optional } from "@icicle-engine/core";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication } from "playwright";
import { afterEach, expect, test } from "vitest";
import { editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";
import { outsideProject } from "./test/outside-project.ts";

const layouts = join(process.env.ICICLE_CONFIG_DIR as string, "editor", "layouts.toml");
const { inspector } = { inspector: enUS.inspector.title };

let editor: Optional<ElectronApplication>;

afterEach(async () => {
  await editor?.close();
  editor = undefined;
});

/** The Editor on `project`, once its tree shows the start Scene. */
async function open(project: string) {
  const launched = await launchEditor({ project, pageQuery: "locale=en-US" });
  editor = launched.editor;
  const ui = editorUi(launched.page);
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
  return ui;
}

test("a Layout saved by name in one Project's Editor applies in another Project's", async () => {
  const [a, b] = [await outsideProject(), await outsideProject()];
  let ui = await open(a);
  await ui.tabMenu(inspector, enUS.dock.close);
  await ui.viewportLayout(enUS.commands.viewSplit2);
  await ui.menu(enUS.shell.menuView, enUS.commands.layoutSave);
  await ui.quickPick(enUS.commands.layoutSave, "动画");
  await expect.poll(() => readFile(layouts, "utf8").catch(() => "")).toContain('name = "动画"');
  await editor?.close();

  ui = await open(b);
  expect(await ui.tab(inspector).count()).toBe(1);
  await ui.menu(enUS.shell.menuView, enUS.commands.layoutApply);
  await ui.quickPick(enUS.commands.layoutApply, "动画");
  await expect.poll(() => ui.tab(inspector).count()).toBe(0);
  await expect.poll(() => ui.viewportCell(1).isVisible()).toBe(true);
  // And it is Project B's Layout from then on.
  await expect
    .poll(() => readFile(join(b, ".icicle", "editor", "layout.toml"), "utf8").catch(() => ""))
    .toMatch(/split = 2/);
});
