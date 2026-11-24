import { mkdir, readFile, rm, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import { decode } from "fast-png";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";

/** A Project whose Game paints the left half of its View magenta. */
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));
const layoutFile = `${project}/.icicle/editor/layout.json`;
const { viewport, game, inspector, assets, tree, console } = {
  viewport: enUS.viewport.title,
  game: enUS.game.title,
  inspector: enUS.inspector.title,
  assets: enUS.assets.title,
  tree: enUS.tree.title,
  console: enUS.console.title,
};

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
  // From the default layout.
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  server = await serveProject(project);
  base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/?locale=en-US`],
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

/** The color in the middle of the left quarter of the viewport, which the Game paints magenta. */
async function leftQuarter(): Promise<number[]> {
  const shot = decode(await ui.viewportCanvas().screenshot());
  const at =
    shot.channels * (Math.floor(shot.height / 2) * shot.width + Math.floor(shot.width / 4));
  return [...shot.data.slice(at, at + 3)];
}

/** How many frames the Edit App has rendered. */
const frames = async () =>
  (
    (await editCall("perf.read", { names: ["icicle.render.frames"] })) as {
      counters: Record<string, number>;
    }
  ).counters["icicle.render.frames"] ?? 0;

/** The viewport still shows the Edit App's frames, in the canvas it had from the start. */
async function expectPresenting(): Promise<void> {
  await expect.poll(leftQuarter).toEqual([255, 0, 255]);
  const before = await frames();
  await expect.poll(frames).toBeGreaterThan(before);
  expect(await ui.viewportCanvas("edit").evaluate((c) => "first" in c.dataset)).toBe(true);
}

test("the Editor opens on the default layout: entities and inspector in groups of their own, the Game view among the viewport's tabs, the console among the assets'", async () => {
  await expect.poll(leftQuarter, { timeout: 60_000 }).toEqual([255, 0, 255]);
  for (const title of [tree, inspector]) {
    expect(await ui.groupOf(title)).toEqual([title]);
  }
  expect(await ui.groupOf(viewport)).toEqual([viewport, game]);
  expect(await ui.activeTab(viewport)).toBe(true);
  expect(await ui.groupOf(assets)).toEqual([assets, console]);
});

test("the viewport keeps its canvas and its frames through being covered by another tab, floating, docking back and maximizing", async () => {
  await ui.viewportCanvas("edit").evaluate((c) => {
    c.dataset.first = "";
  });
  await ui.tab(inspector).dragTo(ui.viewportCanvas());
  await expect.poll(() => ui.groupOf(viewport)).toEqual([viewport, game, inspector]);
  await ui.tab(viewport).click();
  await expectPresenting();

  await ui.tabMenu(viewport, enUS.dock.float);
  await expectPresenting();
  await ui.tabMenu(viewport, enUS.dock.dockGroup);
  await expectPresenting();

  const width = async () => (await ui.viewportCanvas().boundingBox())?.width ?? 0;
  const docked = await width();
  await ui.tab(viewport).dblclick();
  await expect.poll(width).toBeGreaterThan(docked);
  await expectPresenting();
  await ui.tab(viewport).dblclick();
  await expect.poll(width).toBe(docked);
});

test("the layout is kept with the Project and comes back on reload", async () => {
  await ui.tab(tree).dragTo(page.locator("[data-panel=assets]"));
  await expect.poll(() => ui.groupOf(tree)).toEqual([assets, console, tree]);
  // Written once the layout has stayed put for half a second.
  await expect
    .poll(() => readFile(layoutFile, "utf8").catch(() => ""))
    .toMatch(/"views": \[\s*"assets",\s*"console",\s*"tree"\s*\]/);
  const saved = await ui.groupOf(viewport);

  await page.reload();
  await expect.poll(() => ui.groupOf(tree), { timeout: 60_000 }).toEqual([assets, console, tree]);
  expect(await ui.groupOf(viewport)).toEqual(saved);
  await expect.poll(leftQuarter, { timeout: 60_000 }).toEqual([255, 0, 255]);
});

test("View › Reset Layout brings back the default layout", async () => {
  await ui.menu(enUS.shell.menuView, enUS.commands.viewResetLayout);
  for (const title of [tree, inspector]) {
    await expect.poll(() => ui.groupOf(title)).toEqual([title]);
  }
  expect(await ui.groupOf(viewport)).toEqual([viewport, game]);
  expect(await ui.groupOf(assets)).toEqual([assets, console]);
});

test("the Inspector closed and opened again from the View menu is back on the right, focused", async () => {
  await ui.tabMenu(inspector, enUS.dock.close);
  await expect.poll(() => ui.tab(inspector).count()).toBe(0);
  await ui.menu(enUS.shell.menuView, enUS.commands.viewShowPanelInspector);
  await expect.poll(() => ui.groupOf(inspector)).toEqual([inspector]);
  const left = async (title: string) => (await ui.tab(title).boundingBox())?.x ?? 0;
  expect(await left(inspector)).toBeGreaterThan(await left(viewport));
  expect(await ui.focusedPanel()).toBe("inspector");
});

test("a Scene with no Camera shows through a default editor camera, which the wheel zooms", async () => {
  const scene = ".icicle/test/no-camera.scene.json";
  await mkdir(`${project}/.icicle/test`, { recursive: true });
  await writeFile(
    `${project}/${scene}`,
    JSON.stringify({ format: "icicle.scene@1", components: {}, entities: [] }),
  );
  const url = new URL(page.url());
  url.searchParams.set("scene", scene);
  await page.goto(url.href);
  /** The View on the window, as an agent reads it. */
  const windowView = async () =>
    (
      (await editCall("render.view_info").catch(() => ({ views: [] }))) as {
        views: {
          window: string | null;
          override: boolean;
          camera: number | null;
          view: number[];
        }[];
      }
    ).views.find((v) => v.window === "main");
  await expect
    .poll(windowView, { timeout: 60_000 })
    .toMatchObject({ override: true, camera: null });
  const before = (await windowView())?.view;

  const box = await ui.viewportCanvas().boundingBox();
  if (!box) throw new Error("The viewport is not shown.");
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.wheel(0, 200);
  await expect.poll(async () => (await windowView())?.view).not.toEqual(before);
});
