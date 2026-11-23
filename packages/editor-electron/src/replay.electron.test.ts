import { rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import type { LoggedCall } from "@icicle-engine/editor";
import { _electron, type ElectronApplication, type Locator, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { electronTestArgs } from "./electron-test-args.ts";
import { serveProject } from "./server.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));

let server: ViteDevServer;
let base: string;
let editor: ElectronApplication;
let page: Page;

interface Answer {
  readonly result?: unknown;
  readonly error?: { readonly message: string; readonly data?: { readonly kind?: string } };
}

/** POSTs one JSON-RPC call to the Relay, as `icicle rpc --url <base><path> <method> <params>` does. */
async function post(path: string, method: string, params?: unknown): Promise<Answer> {
  const response = await fetch(`${base}${path}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  return (await response.json()) as Answer;
}
async function relayCall(path: string, method: string, params: object = {}): Promise<unknown> {
  const { result, error } = await post(path, method, params);
  if (error) throw new Error(JSON.stringify(error));
  return result;
}
const editRpc = "/__icicle/rpc/edit";
const announced = async () =>
  ((await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[]).map(
    (a) => a.appId,
  );

beforeAll(async () => {
  server = await serveProject(project);
  base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/?record`],
    env: { ...process.env, ICICLE_EDITOR_PROJECT: project },
  });
  page = await editor.firstWindow();
});

afterAll(async () => {
  await editor?.close();
  await server?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  await rm(`${project}/assets/sprites/crate.png.import.json`, { force: true });
});

const worldHash = async () => ((await relayCall(editRpc, "world.hash")) as { hash: string }).hash;
const componentsOf = async (entity: string) =>
  (
    (await relayCall(editRpc, "world.get_components", { entity })) as {
      entity: number;
      components: Record<string, Record<string, unknown>>;
    }
  ).components;
const entityOf = async (sceneId: string) =>
  ((await relayCall(editRpc, "world.get_components", { entity: sceneId })) as { entity: number })
    .entity;
const treeRow = (name: string) =>
  page.locator("[data-panel=tree] li > button", { hasText: new RegExp(`^${name}$`) });
const inspected = (component: string) =>
  page.locator(`[data-panel=inspector] [data-component="${component}"]`);
const toolbarButton = (name: string) =>
  page.locator("[data-panel=toolbar]").getByRole("button", { name, exact: true });
const assetRow = (path: string) =>
  page.locator(`[data-panel=assets] li[data-path="${path}"] > button`);
const inspectorTitle = () => page.locator("[data-panel=inspector] h2").textContent();

async function select(name: string): Promise<void> {
  await treeRow(name).click();
  await expect.poll(inspectorTitle).toBe(`Inspector · ${name}`);
}
/** Types a new `value` into an inspector field and commits it. */
async function enter(field: Locator, value: string): Promise<void> {
  await field.fill(value);
  await field.press("Enter");
}
/** Commits a value to each field of an inspected Component in one go, before any is read back. */
async function enterAtOnce(component: string, values: Record<string, string>): Promise<void> {
  await inspected(component).evaluate((form, values) => {
    for (const [label, value] of Object.entries(values)) {
      const input = form.querySelector<HTMLInputElement>(`input[aria-label="${label}"]`);
      if (!input) throw new Error(`There is no field ${label}.`);
      input.value = value;
      input.dispatchEvent(new Event("change"));
    }
  }, values);
}
/** Clicks Spawn Entity `times` times in one go, before the tree lists any of the new Entities. */
async function spawnAtOnce(times: number): Promise<void> {
  await page
    .getByRole("button", { name: "Spawn Entity", exact: true })
    .evaluate((button: HTMLElement, times) => {
      for (let i = 0; i < times; i++) button.click();
    }, times);
}
const playApp = async () =>
  ((await relayCall("/__icicle/rpc", "host.apps")) as { appId: string; status: string }[]).find(
    (a) => a.appId === "play",
  );

interface View {
  target: string;
  override: boolean;
  viewport: number[];
  view: number[];
  projection: number[];
}
const windowView = async () =>
  ((await relayCall(editRpc, "render.view_info")) as { views: View[] }).views.find(
    (v) => v.target === "window",
  ) as View;
/** The window pixel a world point lands on in a View. */
function pixelOf({ view, projection, viewport: [, , w = 0, h = 0] }: View, point: number[]) {
  const times = (m: number[], v: number[]) =>
    [0, 1, 2, 3].map((r) => v.reduce((s, x, c) => s + (m[4 * c + r] as number) * x, 0));
  const [x = 0, y = 0, , clipW = 1] = times(projection, times(view, [...point, 1]));
  return [(x / clipW + 1) * (w / 2), (1 - y / clipW) * (h / 2)] as [number, number];
}
const canvas = () => page.locator('[data-panel=viewport] canvas[data-app="edit"]');
/** The page position of a window pixel of the viewport. */
async function onPage([x, y]: [number, number]): Promise<[number, number]> {
  const box = await canvas().boundingBox();
  const [, , w = 1, h = 1] = (await windowView()).viewport;
  if (!box) throw new Error("The viewport is not shown.");
  return [box.x + (x * box.width) / w, box.y + (y * box.height) / h];
}
const nextFrame = () => page.evaluate(() => new Promise(requestAnimationFrame));

/** Works every part of the Editor through its UI alone, each step landing before the next. */
async function editorSession(): Promise<void> {
  // The Camera draws Sprites: a string field.
  await select("camera");
  await enter(inspected("icicle.Camera").getByLabel("path"), "icicle.2d");
  await expect
    .poll(async () => (await componentsOf("camera"))["icicle.Camera"]?.path)
    .toBe("icicle.2d");

  // Three Entities, each named apart from the others the tree does not list yet.
  const spawned = ["Transform-1", "Transform-2", "Transform-3"];
  await spawnAtOnce(3);
  await expect
    .poll(() => Promise.all(spawned.map((name) => treeRow(name).count())))
    .toEqual([1, 1, 1]);

  // A 2 m Sprite 2 m right of the origin, with an image dragged from the asset browser.
  await select("Transform-1");
  await enter(inspected("icicle.Transform").getByLabel("translation[0]"), "2");
  await page.getByLabel("Add Component").selectOption("icicle.Sprite");
  await expect.poll(() => inspected("icicle.Sprite").count()).toBe(1);
  // Both items of one array field, the second written before the first is read back.
  await enterAtOnce("icicle.Sprite", { "size[0]": "2", "size[1]": "2" });
  await assetRow("sprites/crate.png").dragTo(inspected("icicle.Sprite").getByLabel("texture"));
  await expect
    .poll(async () => (await componentsOf("Transform-1"))["icicle.Sprite"])
    .toMatchObject({ size: [2, 2], texture: "icicle.texture:sprites/crate.png" });
  expect((await componentsOf("Transform-1"))["icicle.Transform"]?.translation).toEqual([2, 0, 0]);

  // An Import Setting.
  await assetRow("sprites/crate.png").click();
  const pixelsPerUnit = page
    .locator("[data-panel=assets] [data-settings]")
    .getByLabel("pixelsPerUnit");
  await pixelsPerUnit.fill("32");
  await pixelsPerUnit.press("Enter");
  await expect
    .poll(() => relayCall(editRpc, "asset.info", { ref: "icicle.texture:sprites/crate.png" }))
    .toMatchObject({ settings: { pixelsPerUnit: 32 } });

  // Reparented by drag and drop in the tree, then through an Entity field.
  await treeRow("Transform-3").dragTo(treeRow("Transform-2"));
  const second = await entityOf("Transform-2");
  await expect
    .poll(async () => (await componentsOf("Transform-3"))["icicle.ChildOf"])
    .toEqual({ parent: second });
  await select("Transform-3");
  await enter(inspected("icicle.ChildOf").getByLabel("parent"), "Transform-1");
  const first = await entityOf("Transform-1");
  await expect
    .poll(async () => (await componentsOf("Transform-3"))["icicle.ChildOf"])
    .toEqual({ parent: first });

  // A Component added, edited, removed, and the removal undone, redone and undone.
  await select("Transform-2");
  await page.getByLabel("Add Component").selectOption("fixture.Spin");
  await expect.poll(() => inspected("fixture.Spin").count()).toBe(1);
  const spin = inspected("fixture.Spin");
  await enter(spin.getByLabel("speed"), "2.5");
  await spin.getByLabel("mode").selectOption("once");
  await enter(spin.getByLabel("label"), "wheel");
  const edited = { speed: 2.5, axis: [0, 0, 0], mode: "once", label: "wheel" };
  await expect
    .poll(async () => (await componentsOf("Transform-2"))["fixture.Spin"])
    .toEqual(edited);
  await spin.getByRole("button", { name: "Remove fixture.Spin" }).click();
  const spinOf = async () => (await componentsOf("Transform-2"))["fixture.Spin"];
  await expect.poll(spinOf).toBeUndefined();
  await toolbarButton("Undo").click();
  await expect.poll(spinOf).toEqual(edited);
  await toolbarButton("Redo").click();
  await expect.poll(spinOf).toBeUndefined();
  await toolbarButton("Undo").click();
  await expect.poll(spinOf).toEqual(edited);

  // The viewport: a click picks the Sprite, its Gizmo drags it along x, the editor camera moves.
  const view = await windowView();
  const center = pixelOf(view, [2, 0, 0]);
  await page.mouse.click(...(await onPage(center)));
  await expect.poll(inspectorTitle).toBe("Inspector · Transform-1");
  const [fromX, fromY] = await onPage([center[0] + 40, center[1]]);
  const [toX] = await onPage([center[0] + 140, center[1]]);
  await page.mouse.move(fromX, fromY);
  await page.mouse.down();
  for (let frame = 1; frame <= 30; frame++) {
    await page.mouse.move(fromX + ((toX - fromX) * frame) / 30, fromY);
    await nextFrame();
  }
  await page.mouse.up();
  const translation = async () =>
    (await componentsOf("Transform-1"))["icicle.Transform"]?.translation as number[];
  await expect.poll(async () => (await translation())[0]).toBeGreaterThan(2.5);
  const box = await canvas().boundingBox();
  if (!box) throw new Error("The viewport is not shown.");
  const [cx, cy] = [box.x + box.width / 2, box.y + box.height / 2];
  await page.mouse.move(cx, cy);
  await page.mouse.down({ button: "right" });
  for (let frame = 1; frame <= 10; frame++) {
    await page.mouse.move(cx + frame * 5, cy + frame * 3);
    await nextFrame();
  }
  await page.mouse.up({ button: "right" });
  await page.mouse.wheel(0, 200);
  await canvas().focus();
  await page.keyboard.press("f");
  await expect.poll(async () => (await windowView()).override).toBe(true);

  // Saved as a file, changed, and the file opened again.
  const saved = ".icicle/test/replay.scene.json";
  await editor.evaluate(({ dialog }, filePath) => {
    dialog.showSaveDialog = async () => ({ canceled: false, filePath });
    dialog.showOpenDialog = async () => ({ canceled: false, filePaths: [filePath] });
  }, `${project}/${saved}`);
  const unsaved = () => page.locator("[data-unsaved]").getAttribute("data-unsaved");
  await toolbarButton("Save As…").click();
  await expect.poll(unsaved).toBe("false");
  await select("Transform-2");
  await page.getByRole("button", { name: "Despawn Entity", exact: true }).click();
  await expect.poll(() => treeRow("Transform-2").count()).toBe(0);
  await toolbarButton("Open…").click();
  await expect.poll(() => treeRow("Transform-2").count()).toBe(1);
  await expect.poll(unsaved).toBe("false");
  await select("Transform-2");
  await enter(inspected("icicle.Transform").getByLabel("translation[1]"), "5");
  await expect.poll(unsaved).toBe("true");

  // Run, Pause, Step, Resume, Stop.
  await toolbarButton("Run").click();
  await expect.poll(playApp).toMatchObject({ status: "running" });
  // Only the Play App's asset browser requests the Material, for its Thumbnail. The request takes
  // effect before Pause: the replay waits for each request to, and a paused App applies none.
  await expect
    .poll(() =>
      relayCall("/__icicle/rpc/play", "asset.info", {
        ref: "icicle.material:models/tri.glb#material/default",
      }),
    )
    .toMatchObject({ state: "ready", pending: false });
  await toolbarButton("Pause").click();
  await expect.poll(playApp).toMatchObject({ status: "paused" });
  const frameOfPlay = async () =>
    ((await relayCall("/__icicle/rpc/play", "world.hash")) as { frame: number }).frame;
  const frame = await frameOfPlay();
  await toolbarButton("Step").click();
  await expect.poll(frameOfPlay).toBe(frame + 1);
  await toolbarButton("Resume").click();
  await expect.poll(playApp).toMatchObject({ status: "running" });
  await toolbarButton("Stop").click();
  await expect.poll(playApp).toBeUndefined();
}

test("every call the Editor made, replayed through the Relay to a fresh Edit App, gives the same World Hash", async () => {
  // The Editor starts here, as long as the hooks may take to: Electron, then its first App Worker.
  await expect.poll(() => treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
  await expect.poll(announced).toContain("edit");
  const start = await worldHash();
  await editorSession();
  const edited = await worldHash();
  expect(edited).not.toBe(start);
  const calls = await page.evaluate(
    () => (window as unknown as { icicleEditorCalls: LoggedCall[] }).icicleEditorCalls,
  );

  // Every call went to an Inspection Method or a Host Method: there is no other channel.
  const { methods } = (await relayCall(editRpc, "rpc.discover")) as {
    methods: { name: string }[];
  };
  // Not one of them failed, except Thumbnails of Assets whose dependencies had yet to take effect,
  // which the Editor draws again once they do; and the Highlight was sent only for a new Selection.
  expect(calls.filter((c) => c.failed && c.error !== "icicle.thumbnail_pending")).toEqual([]);
  const highlights = calls.flatMap((c) =>
    c.method === "render.set_highlight" ? [JSON.stringify(c.params)] : [],
  );
  expect(highlights.filter((h, i) => h === highlights[i - 1])).toEqual([]);
  const listed = new Set(methods.map((m) => m.name));
  const used = new Set(calls.map((c) => c.method));
  expect([...used].filter((m) => !listed.has(m))).toEqual([]);
  // And the session used every kind of write and render-side call the Editor has.
  expect([...used]).toEqual(
    expect.arrayContaining([
      ...["host.project", "host.create_app", "host.dispose_app", "app.pause", "app.step"],
      ...[
        "app.resume",
        "world.apply",
        "scene.save",
        "scene.load",
        "asset.configure",
        "asset.reload",
      ],
      ...["render.set_view_override", "render.set_highlight", "render.debug_draw"],
      ...["render.set_window_size", "render.view_info", "render.bounds", "render.pick"],
    ]),
  );

  // A new page with no Editor is the Project's Host now, with no App yet.
  await page.goto(`${base}/host.html`);
  await expect.poll(announced).toEqual([]);
  await expect.poll(async () => (await post("/__icicle/rpc", "host.apps")).result).toEqual([]);

  const failed: object[] = [];
  for (const [index, { appId, method, params, failed: before }] of calls.entries()) {
    // Over HTTP an agent pulls the Change Feed instead: a subscription pushes, and writes nothing.
    if (method === "rpc.subscribe") continue;
    const path = `/__icicle/rpc${appId ? `/${appId}` : ""}`;
    const { error } = await post(path, method, params);
    if (error && !before) failed.push({ index, appId, method, params, error });
    // The Editor waits for asset.changes to report the Asset ready before reading it; an agent
    // waits for asset.info to say its request took effect, at a Step the replay cannot time.
    if (!error && (method === "asset.load" || method === "asset.reload")) {
      const pending = async () =>
        ((await relayCall(path, "asset.info", params as object)) as { pending: boolean }).pending;
      await expect.poll(pending).toBe(false);
    }
  }
  expect(failed).toEqual([]);
  expect(await worldHash()).toBe(edited);
}, 180_000);
