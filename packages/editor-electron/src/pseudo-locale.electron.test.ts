import { rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { clipped } from "@icicle-engine/editor/clipped";
import { untranslated } from "@icicle-engine/editor/untranslated";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));

let server: ViteDevServer;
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
  server = await serveProject(project);
  base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/?locale=en-XA`],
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
