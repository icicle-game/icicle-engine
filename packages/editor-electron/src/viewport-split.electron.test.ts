import { readFile, rm, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import { decode } from "fast-png";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";

/** A Project whose start Scene holds one Camera, whose View the Game paints the left half of. */
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));
const layoutFile = `${project}/.icicle/editor/layout.json`;

let server: ViteDevServer;
let base: string;
let editor: ElectronApplication;
let page: Page;
let ui: EditorUi;
/** The triangle's Entity that a click in the second cell selects. */
let body: number;

/** POSTs one JSON-RPC call to the Relay, as an agent would. */
async function call(path: string, method: string, params: object = {}): Promise<unknown> {
  const response = await fetch(`${base}${path}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result?: unknown; error?: unknown };
  if (error) throw new Error(JSON.stringify(error));
  return result;
}
const editCall = (method: string, params: object = {}) =>
  call("/__icicle/rpc/edit", method, params);

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  server = await serveProject(project);
  base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/?locale=en-US`],
    env: { ...process.env, ICICLE_EDITOR_PROJECT: project },
  });
  page = await editor.firstWindow();
  ui = editorUi(page);
  for (;;) {
    if ((await ui.treeRow("camera").count()) === 1) break;
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  // A triangle at the origin, which forward+ draws in the Windows with no Camera of their own.
  await editCall("world.spawn_entity", {
    components: {
      "icicle.SceneInstance": { scene: "icicle.scene:models/tri.glb#scene" },
      "icicle.Transform": {},
    },
    sceneId: "tri",
  });
});

afterAll(async () => {
  await editor?.close();
  await server?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

interface View {
  window: string | null;
  override: boolean;
  view: number[];
  projection: number[];
  viewport: number[];
}
interface Window {
  id: string;
  enabled: boolean;
  presented: boolean;
  grid: { plane: string } | null;
}
const viewInfo = async () =>
  (await editCall("render.view_info")) as { views: View[]; windows: Window[] };
/** The Edit App's Windows that render. */
const enabled = async () => (await viewInfo()).windows.filter((w) => w.enabled).map((w) => w.id);
/** The View the Viewport on `window` looks through. */
async function viewOf(window: string): Promise<View> {
  const mine = (await viewInfo()).views.filter((v) => v.window === window);
  return (mine.find((v) => v.override) ?? mine[0]) as View;
}
/** Where a world point lands in a View, in its Window's pixels. */
function land({ view, projection, viewport: [, , w = 0, h = 0] }: View, point: number[]) {
  const times = (m: number[], v: number[]) =>
    [0, 1, 2, 3].map((r) => v.reduce((s, x, c) => s + (m[4 * c + r] as number) * x, 0));
  const [x = 0, y = 0, , clipW = 1] = times(projection, times(view, [...point, 1]));
  return [(x / clipW + 1) * (w / 2), (1 - y / clipW) * (h / 2)];
}
/** The page position of a Window pixel in cell `i`. */
async function onPage(i: number, view: View, [x = 0, y = 0]: number[]): Promise<[number, number]> {
  const box = await ui.viewportCell(i).boundingBox();
  const [, , w = 1, h = 1] = view.viewport;
  if (!box) throw new Error(`Cell ${i} is not shown.`);
  return [box.x + (x * box.width) / w, box.y + (y * box.height) / h];
}
/** How many colors the page shows in cell `i`'s canvas. */
async function colors(i: number): Promise<number> {
  const shot = decode(await ui.viewportCell(i).screenshot());
  const seen = new Set<string>();
  for (let p = 0; p < shot.width * shot.height; p += 7) {
    seen.add(shot.data.subarray(shot.channels * p, shot.channels * p + 3).join());
  }
  return seen.size;
}
const likelyBlank = async (window: string) =>
  (
    (await editCall("render.screenshot", { window, path: `.icicle/out/${window}.png` })) as {
      likelyBlank: boolean;
    }
  ).likelyBlank;
const translation = async (entity: number) =>
  (
    (await editCall("world.get_components", { entity })) as {
      components: { "icicle.Transform": { translation: number[] } };
    }
  ).components["icicle.Transform"].translation;
const nextFrame = () => page.evaluate(() => new Promise(requestAnimationFrame));
const cellLabel = (camera: string) =>
  enUS.viewport.cellLabel({ camera, mode: enUS.commands.viewModeLit });

/** Drags the x handle of the Gizmo on `entity` in cell `i`, as `view` shows it, along x. */
async function dragAlongX(i: number, view: View, entity: number): Promise<void> {
  const global = (
    (await editCall("world.get_components", { entity })) as {
      components: { "icicle.GlobalTransform": { matrix: number[] } };
    }
  ).components["icicle.GlobalTransform"].matrix;
  const at = [3, 7, 11].map((i) => global[i] as number);
  const origin = land(view, at);
  const along = land(view, [(at[0] as number) + 1, at[1] as number, at[2] as number]);
  const unit = [0, 1].map((i) => (along[i] as number) - (origin[i] as number));
  const length = Math.hypot(unit[0] as number, unit[1] as number);
  const step = (pixels: number) =>
    [0, 1].map((i) => (origin[i] as number) + ((unit[i] as number) / length) * pixels);
  const [fromX, fromY] = await onPage(i, view, step(40));
  const [toX, toY] = await onPage(i, view, step(140));
  await page.mouse.move(fromX, fromY);
  await page.mouse.down();
  for (let frame = 1; frame <= 10; frame++) {
    await page.mouse.move(
      fromX + ((toX - fromX) * frame) / 10,
      fromY + ((toY - fromY) * frame) / 10,
    );
    await nextFrame();
  }
  await page.mouse.up();
}

test("Two Viewports shows the main Window and a second one side by side, each presenting, the second labelled with its camera preset", async () => {
  await ui.viewportLayout(enUS.commands.viewSplit2);
  await expect.poll(enabled).toEqual(["main", "viewport-2"]);
  expect((await viewInfo()).windows.every((w) => w.presented)).toBe(true);
  // The second cell starts on Top, which sees the triangle at the origin edge on; Front faces it.
  await expect(ui.viewportCellLabel(1).textContent()).resolves.toBe(
    cellLabel(enUS.commands.viewCameraTop),
  );
  await ui.viewportCell(1).focus();
  await page.keyboard.press("1");
  await expect
    .poll(() => ui.viewportCellLabel(1).textContent())
    .toBe(cellLabel(enUS.commands.viewCameraFront));
  const [left, right] = [
    await ui.viewportCell(0).boundingBox(),
    await ui.viewportCell(1).boundingBox(),
  ];
  expect(right?.x).toBeGreaterThan((left?.x ?? 0) + (left?.width ?? 0) - 2);
  expect(right?.y).toBe(left?.y);
  for (const window of ["main", "viewport-2"]) {
    await expect.poll(() => likelyBlank(window)).toBe(false);
  }
  for (const cell of [0, 1]) await expect.poll(() => colors(cell)).toBeGreaterThan(1);
});

test("each cell draws the ground grid across what its preset looks at: xz in perspective and from the top, xy from the front; Ground Grid clears it, and a rebuild of the Edit App draws it again", async () => {
  const planes = async () =>
    Object.fromEntries((await viewInfo()).windows.map((w) => [w.id, w.grid?.plane ?? null]));
  await expect.poll(planes).toEqual({ main: "xz", "viewport-2": "xy" });
  await ui.viewportCell(1).focus();
  await page.keyboard.press("7");
  await expect.poll(planes).toEqual({ main: "xz", "viewport-2": "xz" });
  await page.keyboard.press("1");
  await expect.poll(planes).toEqual({ main: "xz", "viewport-2": "xy" });

  const grid = ui.command(enUS.commands.viewGrid);
  await grid.click();
  await expect.poll(planes).toEqual({ main: null, "viewport-2": null });
  await grid.click();
  await expect.poll(planes).toEqual({ main: "xz", "viewport-2": "xy" });

  const { generation } = (await call("/__icicle/rpc", "host.rebuild_app", { appId: "edit" })) as {
    generation: number;
  };
  expect(generation).toBeGreaterThan(0);
  await expect.poll(planes, { timeout: 30_000 }).toEqual({ main: "xz", "viewport-2": "xy" });
});

test("the viewport header has its tools on the left, after the tab, and its display options on the right, the statistics rightmost", async () => {
  const box = async (name: string) =>
    (await page.getByRole("button", { name, exact: true }).boundingBox()) ?? { x: 0, width: 0 };
  const tab = await ui.tab(enUS.viewport.title).boundingBox();
  const first = await box(enUS.commands.gizmoNone);
  const stats = await box(enUS.commands.viewStats);
  expect(first.x - ((tab?.x ?? 0) + (tab?.width ?? 0))).toBeLessThan(80);
  // Two cells side by side: the viewport's right edge is the second cell's.
  const right = await ui.viewportCell(1).boundingBox();
  expect((right?.x ?? 0) + (right?.width ?? 0) - (stats.x + stats.width)).toBeLessThan(60);
});

/** The triangle's Window pixel in the second cell that render.pick finds it at. */
async function triangleInSecondCell(view: View): Promise<{ pixel: number[]; entity: number }> {
  // The triangle spans [0, 1] on x and y; which half of that square it fills is the model's.
  for (const point of [
    [0.3, 0.2],
    [0.2, 0.3],
    [0.7, 0.3],
    [0.3, 0.7],
  ]) {
    const pixel = land(view, [...point, 0]).map(Math.floor);
    const hit = (await editCall("render.pick", {
      window: "viewport-2",
      x: pixel[0],
      y: pixel[1],
    })) as { entity: number } | null;
    if (hit) return { pixel, entity: hit.entity };
  }
  throw new Error("The second cell does not show the triangle.");
}

test("a click in the second cell picks what it shows there, and dragging that cell's Gizmo x handle moves it along x", async () => {
  await ui.select("camera");
  // The View once its Window has taken the size of the cell's canvas.
  const cellSize = () =>
    ui
      .viewportCell(1)
      .evaluate((c) =>
        [c.clientWidth, c.clientHeight].map((v) => Math.round(v * devicePixelRatio)),
      );
  await expect
    .poll(async () => (await viewOf("viewport-2")).viewport.slice(2))
    .toEqual(await cellSize());
  const view = await viewOf("viewport-2");
  const { pixel, entity } = await triangleInSecondCell(view);
  await page.mouse.click(...(await onPage(1, view, pixel)));
  await expect.poll(ui.selection).toBe("Body");
  body = entity;

  const start = await translation(entity);
  await dragAlongX(1, view, entity);
  await expect
    .poll(async () => (await translation(entity))[0])
    .toBeGreaterThan((start[0] as number) + 0.01);
  const [, y, z] = await translation(entity);
  expect([y, z]).toEqual(start.slice(1));
});

test("F with the focus in the second cell moves that cell's camera alone", async () => {
  const mainView = (await viewOf("main")).view;
  const before = (await viewOf("viewport-2")).view;
  await ui.viewportCell(1).focus();
  await page.keyboard.press("f");
  await expect.poll(async () => (await viewOf("viewport-2")).view).not.toEqual(before);
  expect((await viewOf("main")).view).toEqual(mainView);
});

test("7 turns the focused cell's camera straight down, orthographic; there the x handle moves along x alone, the right button pans without turning, and 5 goes back to perspective", async () => {
  const projectionKind = async () => (await viewOf("main")).projection[15];
  await ui.viewportCell(0).focus();
  await page.keyboard.press("5");
  await expect.poll(projectionKind).toBe(0);
  await page.keyboard.press("7");
  await expect.poll(projectionKind).toBe(1);
  // The view matrix's third row is the camera's back, which looks down -Y.
  expect((await viewOf("main")).view[6]).toBeCloseTo(1, 6);
  const top = (await viewOf("main")).view;
  await page.keyboard.press("f");
  await expect.poll(async () => (await viewOf("main")).view).not.toEqual(top);

  const start = await translation(body);
  await dragAlongX(0, await viewOf("main"), body);
  await expect
    .poll(async () => (await translation(body))[0])
    .toBeGreaterThan((start[0] as number) + 0.01);
  const [, y, z] = await translation(body);
  expect([y, z]).toEqual(start.slice(1));

  const before = (await viewOf("main")).view;
  const box = await ui.viewportCell(0).boundingBox();
  const [cx, cy] = [(box?.x ?? 0) + (box?.width ?? 0) / 2, (box?.y ?? 0) + (box?.height ?? 0) / 2];
  await page.mouse.move(cx, cy);
  await page.mouse.down({ button: "right" });
  for (let frame = 1; frame <= 10; frame++) {
    await page.mouse.move(cx + 6 * frame, cy + 3 * frame);
    await nextFrame();
  }
  await page.mouse.up({ button: "right" });
  await expect.poll(async () => (await viewOf("main")).view).not.toEqual(before);
  const after = (await viewOf("main")).view;
  for (const i of [0, 1, 2, 4, 5, 6, 8, 9, 10]) {
    expect(after[i]).toBeCloseTo(before[i] as number, 6);
  }

  await page.keyboard.press("5");
  await expect.poll(projectionKind).toBe(0);
});

test("Four Viewports renders four Windows; One Viewport then shows the focused cell alone and disables the rest; Two focuses the first cell", async () => {
  await ui.viewportLayout(enUS.commands.viewSplit4);
  const all = ["main", "viewport-2", "viewport-3", "viewport-4"];
  await expect.poll(enabled).toEqual(all);
  // The fourth cell starts on Right, which sees the triangle edge on, as Top does.
  await ui.viewportCell(3).focus();
  await page.keyboard.press("1");
  for (const window of all) await expect.poll(() => likelyBlank(window)).toBe(false);

  await ui.viewportCell(2).focus();
  await ui.viewportLayout(enUS.commands.viewSplit1);
  await expect.poll(enabled).toEqual(["viewport-3"]);
  expect(await ui.viewportCanvas().count()).toBe(1);
  expect(await ui.viewportCell(2).isVisible()).toBe(true);

  await ui.viewportLayout(enUS.commands.viewSplit2);
  await expect.poll(enabled).toEqual(["main", "viewport-2"]);
});

test("while another tab covers the viewport or another group is maximized, no Window renders", async () => {
  await ui.tab(enUS.inspector.title).dragTo(ui.viewportCell(0));
  await expect.poll(() => ui.groupOf(enUS.viewport.title)).toContain(enUS.inspector.title);
  await expect.poll(enabled).toEqual([]);
  await ui.tab(enUS.viewport.title).click();
  await expect.poll(enabled).toEqual(["main", "viewport-2"]);

  await ui.tab(enUS.assets.title).dblclick();
  await expect.poll(enabled).toEqual([]);
  await ui.tab(enUS.assets.title).dblclick();
  await expect.poll(enabled).toEqual(["main", "viewport-2"]);
  await ui.menu(enUS.shell.menuView, enUS.commands.viewResetLayout);
});

test("Play shows the Play App's one canvas over the whole viewport, with the Layout menu disabled; Stop brings the split back", async () => {
  await ui.command(enUS.commands.runToggle({ playing: false })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("play");
  await expect.poll(() => ui.viewportCanvas().count()).toBe(1);
  expect(await ui.viewportCanvas().getAttribute("data-app")).toBe("play");
  const layout = page.locator(`[aria-label^="${enUS.viewport.layout}:"]`);
  expect(await layout.getAttribute("aria-disabled")).toBe("true");

  await ui.command(enUS.commands.runToggle({ playing: true })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("edit");
  await expect.poll(() => ui.viewportCanvas().count()).toBe(2);
  await expect.poll(enabled).toEqual(["main", "viewport-2"]);
});

test("the split and the cells' camera presets are kept with the Layout and come back on reload", async () => {
  await expect
    .poll(async () => JSON.parse(await readFile(layoutFile, "utf8").catch(() => "{}")).viewport)
    .toEqual({ split: 2, focused: 0, presets: ["perspective", "front", "front", "front"] });
  await page.reload();
  await expect.poll(enabled, { timeout: 60_000 }).toEqual(["main", "viewport-2"]);
  await expect
    .poll(() => ui.viewportCellLabel(1).textContent())
    .toBe(cellLabel(enUS.commands.viewCameraFront));
  expect(
    await page
      .locator(`[aria-label="${enUS.viewport.layoutButton({ layout: enUS.commands.viewSplit2 })}"]`)
      .count(),
  ).toBe(1);
});

test("a new perspective cell starts at the first cell's pivot in perspective, also when the first cell looks through an orthographic preset", async () => {
  const layout = JSON.parse(await readFile(layoutFile, "utf8"));
  layout.viewport = { split: 4, focused: 0, presets: ["top", "front", "perspective", "front"] };
  await writeFile(layoutFile, JSON.stringify(layout));
  await page.reload();
  const all = ["main", "viewport-2", "viewport-3", "viewport-4"];
  await expect.poll(enabled, { timeout: 60_000 }).toEqual(all);
  await expect.poll(async () => (await viewOf("main")).projection[15]).toBe(1);
  await expect
    .poll(async () => (await viewOf("viewport-3")).override, { timeout: 30_000 })
    .toBe(true);
  expect((await viewOf("viewport-3")).projection[15]).toBe(0);
});
