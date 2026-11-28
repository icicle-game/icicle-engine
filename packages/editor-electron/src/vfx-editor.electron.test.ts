import { readFile, rm, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { parseToml } from "@icicle-engine/core";
import { clipped } from "@icicle-engine/editor/clipped";
import { enUS } from "@icicle-engine/editor/messages";
import { untranslated } from "@icicle-engine/editor/untranslated";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const vfxFile = `${project}/assets/smoke.ivfx`;

const initialVfx = `format = "icicle.vfx@1"
boundsHalfExtent = [2, 2, 2]

[[emitters]]
name = "smoke"
capacity = 128

[emitters.spawn]
rate = 12

[emitters.render]
mode = "billboard"
blend = "alpha"
`;

let editor: ElectronApplication;
let page: Page;
let ui: EditorUi;

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  await writeFile(vfxFile, initialVfx);
  ({ editor, page } = await launchEditor({ project, pageQuery: "locale=en-US" }));
  ui = editorUi(page);
  while ((await ui.treeRow("camera").count()) !== 1) {
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
});

afterAll(async () => {
  await editor?.close();
  await rm(vfxFile, { force: true });
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

test("opening a .ivfx asset opens the VFX Graph panel, edits a stage parameter, and saves canonical TOML to disk", async () => {
  await expect.poll(() => ui.assetRow("smoke.ivfx").count(), { timeout: 30_000 }).toBe(1);
  await ui.assetRow("smoke.ivfx").click();
  await page.getByRole("button", { name: enUS.assets.openInVfxGraph }).click();

  await ui.vfxNode(0, "spawn").waitFor();
  await ui.vfxNode(0, "render").waitFor();

  await ui.vfxNode(0, "spawn").click();
  const rateField = ui.vfxPanel().getByLabel(enUS.vfx.spawnRate, { exact: true });
  await ui.enter(rateField, "36");

  const saveBtn = ui.vfxPanel().getByRole("button", { name: enUS.vfx.save, exact: true });
  await expect.poll(() => saveBtn.isEnabled()).toBe(true);
  await saveBtn.click();

  await expect
    .poll(async () => {
      const parsed = parseToml(await readFile(vfxFile, "utf8")) as {
        emitters: { spawn: { rate: number } }[];
      };
      return parsed.emitters[0]?.spawn.rate;
    })
    .toBe(36);
  const raw = await readFile(vfxFile, "utf8");
  expect(raw.trimStart().startsWith("{")).toBe(false);
});

test("VFX Graph panel has no untranslated or clipped text under en-XA", async () => {
  const url = new URL(page.url());
  url.searchParams.set("locale", "en-XA");
  await page.goto(url.href);
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);

  await ui.assetRow("smoke.ivfx").dblclick();
  await ui.vfxNode(0, "spawn").waitFor();

  expect(await ui.vfxPanel().evaluate(untranslated)).toEqual([]);
  expect(await ui.vfxPanel().evaluate(clipped)).toEqual([]);
});
