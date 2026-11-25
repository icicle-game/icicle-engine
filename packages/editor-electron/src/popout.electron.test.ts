import { readFile, rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const { viewport, inspector, tree } = {
  viewport: enUS.viewport.title,
  inspector: enUS.inspector.title,
  tree: enUS.tree.title,
};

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
  // From the default layout.
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  ({ editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-US" }));
  ui = editorUi(page);
  // Once the page has announced the Edit App to the Relay.
  for (;;) {
    const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
    if (listed.some((l) => l.appId === "edit")) break;
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
});

afterAll(async () => {
  await editor?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

/** Pops the group of the tab `title` out by its tab's menu: the popout window's page. */
async function popOut(title: string): Promise<Page> {
  const opened = editor.waitForEvent("window");
  await ui.tabMenu(title, enUS.dock.popOut);
  const popout = await opened;
  await expect.poll(() => editorUi(popout).groupOf(title)).toEqual([title]);
  return popout;
}

/**
 * Whether the Dock shows where a drop would go, with the tab `title` of the main window dragged
 * over the middle of `target`, a panel's content in a popout window.
 */
async function dropZoneOver(title: string, target: ReturnType<Page["locator"]>): Promise<boolean> {
  const box = await target.boundingBox();
  if (!box) throw new Error("The drop target is not shown.");
  const at = { clientX: box.x + box.width / 2, clientY: box.y + box.height / 2 };
  const dragged = await page.evaluateHandle(() => new DataTransfer());
  await ui.tab(title).dispatchEvent("dragstart", { dataTransfer: dragged });
  const over = await target.page().evaluateHandle(() => new DataTransfer());
  await target.dispatchEvent("dragenter", { dataTransfer: over, ...at });
  await target.dispatchEvent("dragover", { dataTransfer: over, ...at });
  const shown = await target.evaluate((t) =>
    [...t.ownerDocument.querySelectorAll(".dv-drop-target-anchor, .dv-drop-target-dropzone")]
      .map((e) => e.getBoundingClientRect())
      .some((r) => r.width > 0 && r.height > 0),
  );
  await target.dispatchEvent("dragleave", { dataTransfer: over, ...at });
  await ui.tab(title).dispatchEvent("dragend", { dataTransfer: dragged });
  return shown;
}

test("a popped-out Inspector works in its own window and returns where it was, as it was", async () => {
  await editCall("world.spawn_entity", {
    components: { "icicle.Transform": {}, "fixture.Spin": {} },
    sceneId: "spinner",
  });
  await ui.select("spinner");
  const popout = await popOut(inspector);
  expect(await popout.evaluate(() => crossOriginIsolated)).toBe(true);
  expect(await ui.tab(inspector).count()).toBe(0);
  const out = editorUi(popout);

  // Solid's delegated events reach the popout window's controls.
  const transform = out.inspected("icicle.Transform").locator(".icicle-section-toggle");
  await transform.click();
  await expect.poll(() => transform.getAttribute("aria-expanded")).toBe("false");
  const label = out.inspected("fixture.Spin").getByLabel("label");
  await label.fill("wheel");
  await label.press("Enter");
  await expect
    .poll(async () => {
      const { components } = (await editCall("world.get_components", {
        entity: "spinner",
      })) as { components: Record<string, { label?: string }> };
      return components["fixture.Spin"]?.label;
    })
    .toBe("wheel");

  // Mod+C copies the Component whose section holds the popout window's focus, only that one.
  await out.inspected("fixture.Spin").locator(".icicle-section-toggle").focus();
  await popout.keyboard.press("Control+C");
  const copied = () => editor.evaluate(({ clipboard }) => clipboard.readText());
  await expect.poll(copied).toContain('[components."fixture.Spin"]');
  expect(await copied()).not.toContain("icicle.Transform");

  // The Command Palette opens in the window the keys are pressed in.
  const palette = (p: Page) => p.getByRole("dialog", { name: enUS.shell.paletteLabel });
  await transform.focus();
  await popout.keyboard.press("Control+Shift+P");
  await expect.poll(() => palette(popout).count()).toBe(1);
  expect(await palette(page).count()).toBe(0);
  await popout.keyboard.press("Escape");
  await expect.poll(() => palette(popout).count()).toBe(0);

  // The tab's menu opens in the popout window, and returns the group to the main window.
  await out.tab(inspector).click({ button: "right" });
  const back = popout.locator(".dv-context-menu-item", {
    hasText: new RegExp(`^${enUS.dock.returnToMain}$`),
  });
  // The item closes the window it is in, which can happen before Playwright's click returns.
  const closed = popout.waitForEvent("close");
  await back.click().catch((e: unknown) => {
    if (!popout.isClosed()) throw e;
  });
  await closed;
  await expect.poll(() => ui.groupOf(inspector)).toEqual([inspector]);
  expect(popout.isClosed()).toBe(true);
  const left = async (title: string) => (await ui.tab(title).boundingBox())?.x ?? 0;
  expect(await left(inspector)).toBeGreaterThan(await left(viewport));
  expect(
    await ui
      .inspected("icicle.Transform")
      .locator(".icicle-section-toggle")
      .getAttribute("aria-expanded"),
  ).toBe("false");
  expect(await ui.inspected("fixture.Spin").getByLabel("label").inputValue()).toBe("wheel");
});

test("a popout window's root takes the main window's language and theme, as they change", async () => {
  const popout = await popOut(inspector);
  const root = (p: Page) =>
    p.evaluate(() => [document.documentElement.lang, document.documentElement.dataset.theme]);
  expect(await root(popout)).toEqual(await root(page));
  await page.evaluate(() => {
    document.documentElement.lang = "zh-CN";
    document.documentElement.dataset.theme = "light";
  });
  await expect.poll(() => root(popout)).toEqual(["zh-CN", "light"]);
  await page.evaluate(() => {
    document.documentElement.lang = "en-US";
    delete document.documentElement.dataset.theme;
  });
  await expect.poll(() => root(popout)).toEqual(["en-US", undefined]);
  await popout.close();
  await expect.poll(() => ui.groupOf(inspector)).toEqual([inspector]);
});

test("a popped-out group opens again in its window's place after the Editor quits and starts again; one the user closed first does not", async () => {
  const layoutFile = `${project}/.icicle/editor/layout.toml`;
  const restart = async () => {
    await editor.close();
    ({ editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-US" }));
    ui = editorUi(page);
  };
  const place = (p: Page) =>
    p.evaluate(() => [window.screenX, window.screenY, window.innerWidth, window.innerHeight]);
  const popouts = () => editor.windows().filter((w) => w.url().endsWith("/popout.html"));

  const popout = await popOut(inspector);
  const where = await place(popout);
  // Written once the layout has stayed put for half a second.
  await expect
    .poll(() => readFile(layoutFile, "utf8").catch(() => ""))
    .toMatch(/^\[\[dock\.popoutGroups\]\]$/m);
  await restart();
  await expect.poll(() => popouts().length, { timeout: 60_000 }).toBe(1);
  const reopened = popouts()[0] as Page;
  await expect.poll(() => editorUi(reopened).groupOf(inspector)).toEqual([inspector]);
  expect(await ui.tab(inspector).count()).toBe(0);
  expect(await place(reopened)).toEqual(where);
  // Readied as one the user pops out.
  expect(await reopened.evaluate(() => document.documentElement.lang)).toBe("en-US");

  await reopened.close();
  await expect.poll(() => ui.groupOf(inspector)).toEqual([inspector]);
  await expect
    .poll(() => readFile(layoutFile, "utf8").catch(() => ""))
    .not.toContain("popoutGroups");
  await restart();
  await expect.poll(() => ui.groupOf(inspector), { timeout: 60_000 }).toEqual([inspector]);
  expect(popouts()).toEqual([]);
});

test("the viewport's tab dragged over a popout window shows no drop zone there; another tab does", async () => {
  const popout = await popOut(inspector);
  const content = popout.locator("[data-panel=inspector]");
  expect(await dropZoneOver(tree, content)).toBe(true);
  expect(await dropZoneOver(viewport, content)).toBe(false);
  await popout.close();
  await expect.poll(() => ui.groupOf(inspector)).toEqual([inspector]);
});
