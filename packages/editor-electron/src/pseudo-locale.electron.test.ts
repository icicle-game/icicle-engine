import { rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { clipped } from "@icicle-engine/editor/clipped";
import { untranslated } from "@icicle-engine/editor/untranslated";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));

let base: string;
let editor: ElectronApplication;
let page: Page;
let ui: EditorUi;

/** POSTs one JSON-RPC call to the Edit App through the Relay, as an agent would. */
async function editCall(method: string, params: object = {}): Promise<unknown> {
  const response = await fetch(`${base}/__icicle/rpc/edit`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result?: unknown; error?: unknown };
  if (error) throw new Error(JSON.stringify(error));
  return result;
}

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  ({ editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-XA" }));
  ui = editorUi(page);
});

afterAll(async () => {
  await editor?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

test("in the pseudo locale every text of the Editor comes from its messages, none is cut off, and the page says which language it is in", async () => {
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
  // An Entity whose fields take every kind of control the inspector has.
  await editCall("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "wheel",
        components: { "icicle.Transform": {}, "fixture.Spin": { label: "wheel" } },
      },
    ],
  });
  await ui.select("wheel");
  await ui.assetRow("models/tri.glb").click();
  await expect.poll(() => ui.assetFile().count()).toBeGreaterThan(0);
  await expect(ui.settings().count()).resolves.toBe(1);

  expect(await page.evaluate(() => document.documentElement.lang)).toBe("en-XA");
  expect(await page.getByRole("tree").getAttribute("aria-label")).toMatch(/^\[.+\]$/);
  expect(await page.locator("body").evaluate(untranslated)).toEqual([]);
  expect(await page.locator("body").evaluate(clipped)).toEqual([]);
});
