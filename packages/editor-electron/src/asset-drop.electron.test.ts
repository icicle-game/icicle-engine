import { mkdir, rm, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import type { Nullable, Optional } from "@icicle-engine/core";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

/** A Project whose start Scene holds one Camera on the main Window; other Windows draw forward+. */
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const material = `${project}/assets/materials/red.imaterial`;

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
  await mkdir(`${project}/assets/materials`, { recursive: true });
  await writeFile(material, 'shadingModel = "icicle.pbr@1"\n');
  ({ editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-US" }));
  ui = editorUi(page);
  while ((await ui.treeRow("camera").count()) === 0) await page.waitForTimeout(100);
  // The second cell looks straight down through forward+, which has depth to hit surfaces in. Its
  // first View comes well after it shows, as when the first compile of forward+ is slow.
  await editCall("render.set_enabled", { enabled: false });
  await ui.viewportLayout(enUS.commands.viewSplit2);
  await page.waitForTimeout(10_000);
  await editCall("render.set_enabled", { enabled: true });
  while ((await cellView()) === undefined) await page.waitForTimeout(100);
});

afterAll(async () => {
  await editor?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  await rm(`${project}/assets/materials`, { recursive: true, force: true });
});

interface View {
  window: Nullable<string>;
  override: boolean;
  view: number[];
  projection: number[];
  viewport: number[];
}
/** The View the second cell's Viewport looks through. */
async function cellView(): Promise<View> {
  const { views } = (await editCall("render.view_info")) as { views: View[] };
  const mine = views.filter((v) => v.window === "viewport-2");
  return (mine.find((v) => v.override) ?? mine[0]) as View;
}
/** Where a world point lands in a View, in its Window's pixels. */
function land({ view, projection, viewport: [, , w = 0, h = 0] }: View, point: number[]) {
  const times = (m: number[], v: number[]) =>
    [0, 1, 2, 3].map((r) => v.reduce((s, x, c) => s + (m[4 * c + r] as number) * x, 0));
  const [x = 0, y = 0, , clipW = 1] = times(projection, times(view, [...point, 1]));
  return [(x / clipW + 1) * (w / 2), (1 - y / clipW) * (h / 2)];
}
/** Drags the asset browser's row of `path` onto the second cell at a Window pixel. */
async function dropAt(path: string, view: View, [x = 0, y = 0]: number[]): Promise<void> {
  const box = await ui.viewportCell(1).boundingBox();
  const [, , w = 1, h = 1] = view.viewport;
  if (!box) throw new Error("The second cell is not shown.");
  await ui.assetRow(path).dragTo(ui.viewportCell(1), {
    targetPosition: { x: (x * box.width) / w, y: (y * box.height) / h },
  });
}
const componentsOf = async (entity: string | number) =>
  (
    (await editCall("world.get_components", { entity })) as {
      components: Record<string, Optional<Record<string, unknown>>>;
    }
  ).components;
const translation = async (entity: string | number) =>
  (await componentsOf(entity))["icicle.Transform"]?.translation as number[];
const undo = () => ui.menu(enUS.shell.menuEdit, enUS.commands.editUndo);

test("a glTF dropped on nothing in the viewport spawns a Scene Instance of it on the ground, selected; one undo takes it away", async () => {
  const view = await cellView();
  const [, , w = 0, h = 0] = view.viewport;
  await dropAt("models/tri.glb", view, [w * 0.25, h * 0.75]);
  await expect.poll(ui.selection).toBe("tri-1");
  expect((await componentsOf("tri-1"))["icicle.SceneInstance"]).toEqual({
    scene: "icicle.scene:models/tri.glb#scene",
  });
  expect(await componentsOf("tri-1")).not.toHaveProperty("icicle.ChildOf");
  const at = await translation("tri-1");
  expect(at[1]).toBeCloseTo(0, 4);
  const [x = 0, y = 0] = land(view, at);
  expect([Math.abs(x - w * 0.25) < 2, Math.abs(y - h * 0.75) < 2]).toEqual([true, true]);

  await undo();
  await expect.poll(() => ui.treeRow("tri-1").count()).toBe(0);
  await expect(componentsOf("tri-1")).rejects.toThrow("icicle.no_entity");
});

test("Place in Scene puts the selected file in the middle of the focused cell, on the ground", async () => {
  await ui.assetRow("models/tri.glb").click();
  await ui.viewportCell(1).focus();
  await page.keyboard.press("Control+Shift+P");
  await page.keyboard.type(enUS.commands.assetPlace);
  // The command is disabled until the App has read the selected file's import, which can take
  // longer than typing its name; Enter on a disabled item does nothing.
  const place = page
    .getByRole("dialog", { name: enUS.shell.paletteLabel })
    .getByRole("option", { name: enUS.commands.assetPlace });
  await expect.poll(() => place.getAttribute("aria-disabled")).not.toBe("true");
  await page.keyboard.press("Enter");
  await expect.poll(ui.selection).toBe("tri-2");
  const view = await cellView();
  const at = await translation("tri-2");
  expect(at[1]).toBeCloseTo(0, 4);
  const [x = 0, y = 0] = land(view, at);
  const [, , w = 0, h = 0] = view.viewport;
  expect([Math.abs(x - w / 2) < 2, Math.abs(y - h / 2) < 2]).toEqual([true, true]);
});

test("dropped on a surface, a glTF lands on it; a Material dropped there becomes its material, which one undo takes back", async () => {
  // The eye of the View looking straight down, which the middle of the cell sees under it.
  const { view: v } = await cellView();
  const eye = [0, 1, 2].map(
    (i) =>
      -(
        (v[4 * i] as number) * (v[12] as number) +
        (v[4 * i + 1] as number) * (v[13] as number) +
        (v[4 * i + 2] as number) * (v[14] as number)
      ),
  );
  const [ex = 0, , ez = 0] = eye;
  // A 4 m triangle lying flat 1 m up, facing the camera above, its middle under the eye.
  const { entity: floor } = (await editCall("world.spawn_entity", {
    components: {
      "icicle.MeshRenderer": { mesh: "icicle.mesh:models/tri.glb#mesh/Tri" },
      "icicle.Transform": {
        translation: [ex - 4 / 3, 1, ez + 4 / 3],
        rotation: [-Math.SQRT1_2, 0, 0, Math.SQRT1_2],
        scale: [4, 4, 4],
      },
    },
    sceneId: "floor",
  })) as { entity: number };
  const view = await cellView();
  const pixel = land(view, [ex, 1, ez]);
  const [px = 0, py = 0] = pixel;
  await expect
    .poll(async () =>
      editCall("render.pick", { window: "viewport-2", x: Math.floor(px), y: Math.floor(py) }),
    )
    .toMatchObject({ entity: floor, point: expect.any(Array) });

  await dropAt("models/tri.glb", view, pixel);
  await expect.poll(ui.selection).toBe("tri-3");
  expect((await translation("tri-3"))[1]).toBeCloseTo(1, 1);

  const before = (await componentsOf("floor"))["icicle.MeshRenderer"]?.material;
  await dropAt("materials/red.imaterial", view, pixel);
  await expect
    .poll(async () => (await componentsOf("floor"))["icicle.MeshRenderer"]?.material)
    .toBe("icicle.material:materials/red.imaterial");
  await undo();
  await expect
    .poll(async () => (await componentsOf("floor"))["icicle.MeshRenderer"]?.material)
    .toEqual(before);
});
