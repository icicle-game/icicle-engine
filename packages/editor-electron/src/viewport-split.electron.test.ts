import { readFile, rm, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import type { Nullable, Optional } from "@icicle-engine/core";
import { enUS } from "@icicle-engine/editor/messages";
import { decode } from "fast-png";
import type { ElectronApplication, Locator, Page } from "playwright";
import { parse, stringify } from "smol-toml";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

/** A Project whose start Scene holds one Camera, whose View the Game paints the left half of. */
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const layoutFile = `${project}/.icicle/editor/layout.toml`;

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
const playCall = (method: string, params: object = {}) =>
  call("/__icicle/rpc/play", method, params);

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  ({ editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-US" }));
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
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

interface View {
  window: Nullable<string>;
  override: boolean;
  view: number[];
  projection: number[];
  viewport: number[];
}
interface Window {
  id: string;
  enabled: boolean;
  presented: boolean;
  grid: Nullable<{ plane: string }>;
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
/** The page position of a Window pixel in `canvas`. */
async function onPage(
  canvas: Locator,
  view: View,
  [x = 0, y = 0]: number[],
): Promise<[number, number]> {
  const box = await canvas.boundingBox();
  const [, , w = 1, h = 1] = view.viewport;
  if (!box) throw new Error(`${canvas} is not shown.`);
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

/** Drags the x handle of the Gizmo on `entity` in `canvas`, as `view` shows it, along x. */
async function dragAlongX(
  canvas: Locator,
  view: View,
  entity: number,
  rpc = editCall,
): Promise<void> {
  const global = (
    (await rpc("world.get_components", { entity })) as {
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
  const [fromX, fromY] = await onPage(canvas, view, step(40));
  const [toX, toY] = await onPage(canvas, view, step(140));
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

test("the viewport header has its tools on the left, after the tabs, and its display options on the right, the statistics rightmost", async () => {
  const box = async (name: string) =>
    (await page.getByRole("button", { name, exact: true }).boundingBox()) ?? { x: 0, width: 0 };
  // The Game view's tab is the last in the viewport's group.
  const tab = await ui.tab(enUS.game.title).boundingBox();
  const first = await box(enUS.commands.gizmoNone);
  const stats = await box(enUS.commands.viewStats);
  expect(first.x - ((tab?.x ?? 0) + (tab?.width ?? 0))).toBeLessThan(80);
  // Two cells side by side: the viewport's right edge is the second cell's.
  const right = await ui.viewportCell(1).boundingBox();
  expect((right?.x ?? 0) + (right?.width ?? 0) - (stats.x + stats.width)).toBeLessThan(60);
});

/** The triangle's pixel in the `window` of the App `rpc` calls that render.pick finds it at. */
async function triangleIn(
  rpc: typeof editCall,
  window: string,
  view: View,
): Promise<{ pixel: number[]; entity: number }> {
  const [, , w = 0, h = 0] = view.viewport;
  // The triangle spans [0, 1] on x and y; which half of that square it fills is the model's.
  for (const point of [
    [0.3, 0.2],
    [0.2, 0.3],
    [0.7, 0.3],
    [0.3, 0.7],
  ]) {
    const pixel = land(view, [...point, 0]).map(Math.floor);
    const [x = -1, y = -1] = pixel;
    if (x < 0 || y < 0 || x >= w || y >= h) continue;
    const hit = (await rpc("render.pick", { window, x: pixel[0], y: pixel[1] })) as Nullable<{
      entity: number;
    }>;
    if (hit) return { pixel, entity: hit.entity };
  }
  throw new Error(`The Window ${window} does not show the triangle.`);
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
  const { pixel, entity } = await triangleIn(editCall, "viewport-2", view);
  await page.mouse.click(...(await onPage(ui.viewportCell(1), view, pixel)));
  await expect.poll(ui.selection).toBe("Body");
  body = entity;

  const start = await translation(entity);
  await dragAlongX(ui.viewportCell(1), view, entity);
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
  await dragAlongX(ui.viewportCell(0), await viewOf("main"), body);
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

test("Run brings the Game view forward with the Play App's main Window; the viewport shows the Play App's viewport Window through an editor camera, the Layout menu disabled; Stop brings the split back", async () => {
  const playInfo = async () =>
    (await playCall("render.view_info").catch(() => ({ views: [], windows: [] }))) as {
      views: View[];
      windows: Window[];
    };
  const playEnabled = async () =>
    (await playInfo()).windows.filter((w) => w.enabled).map((w) => w.id);
  // The Game's Camera draws the World, so a Highlight there would show.
  const camera = (path: string) =>
    editCall("world.mutate_components", {
      entity: "camera",
      components: { "icicle.Camera": { path } },
    });
  await camera("icicle.forwardPlus");
  await ui.command(enUS.commands.runToggle({ playing: false })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("play");
  await expect.poll(() => ui.activeTab(enUS.game.title)).toBe(true);
  await expect.poll(() => ui.gameCanvas().isVisible()).toBe(true);
  await expect
    .poll(async () => (await playInfo()).windows.map((w) => w.id))
    .toEqual(["main", "viewport"]);
  // The viewport, behind the Game view, renders nothing.
  await expect.poll(playEnabled).toEqual(["main"]);

  await ui.tab(enUS.viewport.title).click();
  await expect.poll(playEnabled).toEqual(["viewport"]);
  await expect
    .poll(async () => (await playInfo()).views.some((v) => v.window === "viewport" && v.override))
    .toBe(true);
  expect(await ui.viewportCanvas().count()).toBe(1);
  expect(await ui.viewportCanvas().getAttribute("data-window")).toBe("viewport");
  expect(await ui.viewportCanvas().getAttribute("data-app")).toBe("play");
  const layout = page.locator(`[aria-label^="${enUS.viewport.layout}:"]`);
  expect(await layout.getAttribute("aria-disabled")).toBe("true");

  // A click on the triangle in the viewport selects it in the Play World, outlined there alone.
  const canvasSize = () =>
    ui
      .viewportCanvas("play")
      .evaluate((c) =>
        [c.clientWidth, c.clientHeight].map((v) => Math.round(v * devicePixelRatio)),
      );
  const playView = async (window: string) => {
    const mine = (await playInfo()).views.filter((v) => v.window === window);
    return (mine.find((v) => v.override) ?? mine[0]) as View;
  };
  await expect
    .poll(async () => (await playView("viewport")).viewport.slice(2))
    .toEqual(await canvasSize());
  // F with the focus in the viewport frames the triangle in the Play World.
  await ui.treeRow("tri").click();
  for (let i = 0; i < 6 && (await ui.treeRow("Body").count()) === 0; i++) {
    await page.keyboard.press("ArrowRight");
  }
  await ui.select("Body");
  const unframed = (await playView("viewport")).view;
  await ui.viewportCanvas("play").focus();
  await page.keyboard.press("f");
  await expect.poll(async () => (await playView("viewport")).view).not.toEqual(unframed);
  const view = await playView("viewport");
  // Once the Play App has loaded the triangle's Assets.
  let found: Optional<{ pixel: number[]; entity: number }>;
  await expect
    .poll(async () => {
      found = await triangleIn(playCall, "viewport", view).catch(() => undefined);
      return found !== undefined;
    })
    .toBe(true);
  const { pixel, entity } = found as { pixel: number[]; entity: number };
  const box = await ui.viewportCanvas("play").boundingBox();
  const [, , w = 1, h = 1] = view.viewport;
  if (!box) throw new Error("The Play App's viewport canvas is not shown.");
  // A click on nothing in the corner clears the Selection.
  await page.mouse.click(box.x + 2, box.y + 2);
  await expect.poll(() => ui.selectedTreeRow().count()).toBe(0);
  await page.mouse.click(
    box.x + ((pixel[0] as number) * box.width) / w,
    box.y + ((pixel[1] as number) * box.height) / h,
  );
  await expect.poll(ui.selection).toBe("Body");
  /** How many pixels of the default Highlight color, orange, the Play App's `window` shows. */
  const outline = async (window: string) => {
    const path = `.icicle/out/play-${window}.png`;
    await playCall("render.screenshot", { window, path });
    const shot = decode(await readFile(`${project}/${path}`));
    let count = 0;
    for (let i = 0; i < shot.width * shot.height; i++) {
      const [r, g, b] = shot.data.subarray(shot.channels * i, shot.channels * i + 3);
      if (r === 255 && Math.abs((g as number) - 128) <= 2 && b === 0) count++;
    }
    return count;
  };
  await expect.poll(() => outline("viewport")).toBeGreaterThan(50);
  // The Game's camera 3 m in front of the triangle.
  const { matrix } = (
    (await playCall("world.get_components", { entity })) as {
      components: { "icicle.GlobalTransform": { matrix: number[] } };
    }
  ).components["icicle.GlobalTransform"];
  const [x = 0, y = 0, z = 0] = [3, 7, 11].map((i) => matrix[i] as number);
  await playCall("render.set_view_override", {
    window: "main",
    override: {
      transform: { translation: [x + 0.5, y + 0.5, z + 3], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
    },
  });
  await ui.tab(enUS.game.title).click();
  await expect.poll(playEnabled).toEqual(["main"]);
  await expect
    .poll(async () => (await playInfo()).views.some((v) => v.window === "main" && v.override))
    .toBe(true);
  expect(await outline("main")).toBe(0);
  // What the Editor left out of the Game's picture: outlined on every Window, the triangle shows.
  await playCall("render.set_highlight", { entities: [entity] });
  await expect.poll(() => outline("main")).toBeGreaterThan(50);

  await ui.command(enUS.commands.runToggle({ playing: true })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("edit");
  // The Game view was in front: the viewport comes back in its place.
  await expect.poll(() => ui.activeTab(enUS.viewport.title)).toBe(true);
  await expect.poll(() => ui.viewportCanvas().count()).toBe(2);
  await expect.poll(enabled).toEqual(["main", "viewport-2"]);
  await camera("fixture.path");
  // Saved so, for the reload that follows.
  await expect
    .poll(async () => (await readFile(layoutFile, "utf8")).includes('activeView = "viewport"'))
    .toBe(true);
});

test("while Play is paused, the viewport picks and outlines what it shows, and an Inspector edit and a Gizmo drag show at once with no Step, one undo taking the drag back; the Game view never picks nor takes a pointer event; Stop leaves the Edit World as it was", async () => {
  const playInfo = async () =>
    (await playCall("render.view_info")) as { views: View[]; windows: Window[] };
  const playView = async () => {
    const mine = (await playInfo()).views.filter((v) => v.window === "viewport");
    return (mine.find((v) => v.override) ?? mine[0]) as View;
  };
  const playTranslation = async (entity: number) =>
    (
      (await playCall("world.get_components", { entity })) as {
        components: { "icicle.Transform": { translation: number[] } };
      }
    ).components["icicle.Transform"].translation;
  const frame = async () => ((await playCall("world.hash")) as { frame: number }).frame;
  const paused = async () => ((await playCall("app.info")) as { paused: boolean }).paused;
  const canvas = ui.viewportCanvas("play");
  /** The page's picture of the canvas, once two in a row are the same. */
  const settled = async () => {
    let last = await canvas.screenshot();
    for (;;) {
      await new Promise((resolve) => setTimeout(resolve, 100));
      const shot = await canvas.screenshot();
      if (shot.equals(last)) return shot;
      last = shot;
    }
  };
  /** How many pixels of the default Highlight color, orange, the page shows in the canvas. */
  const outlined = async () => {
    const shot = decode(await canvas.screenshot());
    let count = 0;
    for (let i = 0; i < shot.width * shot.height; i++) {
      const [r = 0, g = 0, b = 0] = shot.data.subarray(shot.channels * i, shot.channels * i + 3);
      if (r >= 250 && Math.abs(g - 128) <= 6 && b <= 6) count++;
    }
    return count;
  };
  const before = await translation(body);

  await ui.command(enUS.commands.runToggle({ playing: false })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("play");
  await ui.command(enUS.commands.runTogglePause({ paused: false })).click();
  await expect.poll(ui.appShown).toEqual({ mode: "play", status: "paused" });
  await ui.tab(enUS.viewport.title).click();
  await expect
    .poll(async () => (await playInfo()).windows.find((w) => w.id === "viewport")?.grid?.plane)
    .toBe("xz");
  await expect
    .poll(async () => (await playView()).viewport.slice(2))
    .toEqual(
      await canvas.evaluate((c) =>
        [c.clientWidth, c.clientHeight].map((v) => Math.round(v * devicePixelRatio)),
      ),
    );
  const step = await frame();

  // F frames the triangle in the Play World, which stays paused throughout.
  await ui.treeRow("tri").click();
  for (let i = 0; i < 6 && (await ui.treeRow("Body").count()) === 0; i++) {
    await page.keyboard.press("ArrowRight");
  }
  await ui.select("Body");
  const unframed = (await playView()).view;
  await canvas.focus();
  await page.keyboard.press("f");
  await expect.poll(async () => (await playView()).view).not.toEqual(unframed);
  const view = await playView();
  let found: Optional<{ pixel: number[]; entity: number }>;
  await expect
    .poll(async () => {
      found = await triangleIn(playCall, "viewport", view).catch(() => undefined);
      return found !== undefined;
    })
    .toBe(true);
  const { pixel, entity } = found as { pixel: number[]; entity: number };
  const box = await canvas.boundingBox();
  if (!box) throw new Error("The Play App's viewport canvas is not shown.");
  await page.mouse.click(box.x + 2, box.y + 2);
  await expect.poll(() => ui.selectedTreeRow().count()).toBe(0);
  await expect.poll(outlined).toBe(0);
  await page.mouse.click(...(await onPage(canvas, view, pixel)));
  await expect.poll(ui.selection).toBe("Body");
  await expect.poll(outlined).toBeGreaterThan(50);

  const picture = await settled();
  const x = ui.inspected("icicle.Transform").getByLabel("translation[0]");
  const edited = (await playTranslation(entity))[0] as number;
  await ui.enter(x, String(edited + 0.25));
  await expect.poll(async () => (await playTranslation(entity))[0]).toBeCloseTo(edited + 0.25, 5);
  await expect.poll(async () => (await canvas.screenshot()).equals(picture)).toBe(false);

  await canvas.focus();
  await page.keyboard.press("w");
  await dragAlongX(canvas, await playView(), entity, playCall);
  await expect.poll(async () => (await playTranslation(entity))[0]).toBeGreaterThan(edited + 0.26);
  await ui.menu(enUS.shell.menuEdit, enUS.commands.editUndo);
  await expect.poll(async () => (await playTranslation(entity))[0]).toBeCloseTo(edited + 0.25, 5);
  expect(await frame()).toBe(step);
  expect(await paused()).toBe(true);

  // Paused or running, a click in the Game view is the Game's: the Selection stays.
  await page.evaluate(() => {
    const seen: boolean[] = [];
    Object.assign(window, { prevented: seen });
    for (const type of ["pointerdown", "pointerup", "mousedown", "mouseup", "contextmenu"]) {
      window.addEventListener(type, (e) => seen.push(e.defaultPrevented));
    }
  });
  await ui.tab(enUS.game.title).click();
  for (const status of ["paused", "running"]) {
    await expect.poll(ui.appShown).toEqual({ mode: "play", status });
    for (const button of ["left", "right"] as const) await ui.gameCanvas().click({ button });
    await nextFrame();
    await nextFrame();
    expect(await ui.selection()).toBe("Body");
    if (status === "paused") {
      await ui.command(enUS.commands.runTogglePause({ paused: true })).click();
    }
  }
  const prevented = await page.evaluate(
    () => (window as unknown as { prevented: boolean[] }).prevented,
  );
  expect(prevented.length).toBeGreaterThan(0);
  expect(prevented.every((p) => !p)).toBe(true);

  await ui.command(enUS.commands.runToggle({ playing: true })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("edit");
  await expect.poll(() => ui.activeTab(enUS.viewport.title)).toBe(true);
  expect(await translation(body)).toEqual(before);
  // Saved so, for the reload that follows.
  await expect
    .poll(async () => (await readFile(layoutFile, "utf8")).includes('activeView = "viewport"'))
    .toBe(true);
});

test("a fixed resolution renders the Game at that size, fitted to the Game view with the frame's color around it; free follows the panel again; the size is kept with the Layout", async () => {
  const mainSize = async () => {
    const info = (await playCall("render.view_info").catch(() => ({ windows: [] }))) as {
      windows: (Window & { size: number[] })[];
    };
    return info.windows.find((w) => w.id === "main")?.size;
  };
  const keptGame = async () => parse(await readFile(layoutFile, "utf8").catch(() => "")).game;
  const size = page.getByLabel(enUS.game.sizeLabel);
  await ui.command(enUS.commands.runToggle({ playing: false })).click();
  await expect.poll(() => ui.activeTab(enUS.game.title)).toBe(true);
  await expect.poll(() => ui.gameCanvas().isVisible()).toBe(true);

  await size.selectOption("1920x1080");
  await expect.poll(mainSize).toEqual([1920, 1080]);
  const host = (await ui.gameView().boundingBox()) as {
    x: number;
    y: number;
    width: number;
    height: number;
  };
  let canvas = { x: 0, y: 0, width: 0, height: 0 };
  await expect
    .poll(async () => {
      canvas = (await ui.gameCanvas().boundingBox()) ?? canvas;
      return Math.round((canvas.width / canvas.height) * 100);
    })
    .toBe(178);
  // Fitted: as wide or as tall as the frame's inside, with 2px of border each side.
  expect(
    Math.min(host.width - 4 - canvas.width, host.height - 4 - canvas.height),
  ).toBeLessThanOrEqual(1);
  const percent = Math.round(
    ((canvas.width * (await page.evaluate(() => devicePixelRatio))) / 1920) * 100,
  );
  expect(await page.getByLabel(enUS.game.scaleLabel).locator("option").first().textContent()).toBe(
    enUS.game.scaleFit({ percent }),
  );
  // Around the picture, amid the wider of the gaps inside the frame's border, the frame's color.
  const [left, top] = [canvas.x - host.x - 2, canvas.y - host.y - 2];
  expect(Math.max(left, top)).toBeGreaterThan(4);
  const [x, y] =
    left > top
      ? [host.x + 2 + left / 2, canvas.y + canvas.height / 2]
      : [canvas.x + canvas.width / 2, host.y + 2 + top / 2];
  const shot = decode(
    await page.screenshot({ clip: { x: Math.floor(x), y: Math.floor(y), width: 1, height: 1 } }),
  );
  const frame = await ui
    .gameView()
    .evaluate((e) => getComputedStyle(e).backgroundColor.match(/\d+/g)?.map(Number));
  for (const [i, value] of (frame as number[]).slice(0, 3).entries()) {
    expect(Math.abs((shot.data[i] as number) - value)).toBeLessThanOrEqual(2);
  }
  await expect.poll(keptGame).toEqual({ size: "1920x1080", scale: "fit" });

  await size.selectOption("free");
  await expect
    .poll(
      async () =>
        JSON.stringify(await mainSize()) ===
        JSON.stringify(
          await ui
            .gameCanvas()
            .evaluate((c) =>
              [c.clientWidth, c.clientHeight].map((v) => Math.round(v * devicePixelRatio)),
            ),
        ),
    )
    .toBe(true);
  expect(await mainSize()).not.toEqual([1920, 1080]);

  await ui.command(enUS.commands.runToggle({ playing: true })).click();
  await expect.poll(async () => (await ui.appShown()).mode).toBe("edit");
  // The Game view's header shows while it is its group's active tab.
  await ui.tab(enUS.game.title).click();
  await size.selectOption("9:16");
  await expect.poll(keptGame).toEqual({ size: "9:16", scale: "fit" });
  await page.reload();
  await expect.poll(() => ui.tab(enUS.game.title).count(), { timeout: 60_000 }).toBe(1);
  await ui.tab(enUS.game.title).click();
  await expect.poll(() => size.inputValue()).toBe("9:16");
  await size.selectOption("free");
  await ui.tab(enUS.viewport.title).click();
  await expect.poll(keptGame).toEqual({ size: "free", scale: "fit" });
  // The reload starts the Edit App again; the next test calls it at once.
  await expect.poll(() => editCall("app.info").then(() => true), { timeout: 60_000 }).toBe(true);
});

test("the split and the cells' camera presets are kept with the Layout and come back on reload", async () => {
  await expect
    .poll(async () => parse(await readFile(layoutFile, "utf8").catch(() => "")).viewport)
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
  const layout = parse(await readFile(layoutFile, "utf8"));
  layout.viewport = { split: 4, focused: 0, presets: ["top", "front", "perspective", "front"] };
  await writeFile(layoutFile, stringify(layout));
  await page.reload();
  const all = ["main", "viewport-2", "viewport-3", "viewport-4"];
  await expect.poll(enabled, { timeout: 60_000 }).toEqual(all);
  await expect.poll(async () => (await viewOf("main")).projection[15]).toBe(1);
  await expect
    .poll(async () => (await viewOf("viewport-3")).override, { timeout: 30_000 })
    .toBe(true);
  expect((await viewOf("viewport-3")).projection[15]).toBe(0);
});
