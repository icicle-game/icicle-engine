import { readFile, rm, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { type Nullable, parseToml } from "@icicle-engine/core";
import { decode } from "fast-png";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const materialFile = `${project}/assets/m.imaterial`;
/** A red unlit Material drawn from both sides, so the triangle shows its color as it is. */
const redMaterial = `shadingModel = "icicle.unlit@2"

[params]
baseColorFactor = [1.0, 0.0, 0.0, 1.0]

[renderState]
doubleSided = true
`;

let base: string;
let editor: ElectronApplication;
let page: Page;
let ui: EditorUi;

async function call(appId: string, method: string, params: object = {}): Promise<unknown> {
  const response = await fetch(`${base}/__icicle/rpc/${appId}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result?: unknown; error?: unknown };
  if (error) throw new Error(JSON.stringify(error));
  return result;
}

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  await writeFile(materialFile, redMaterial);
  ({ editor, page, base } = await launchEditor({ project, pageQuery: "locale=en-US" }));
  ui = editorUi(page);
  while ((await ui.treeRow("camera").count()) !== 1) {
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  // A triangle at the origin of the red Material, which forward+ draws in the viewport.
  await call("edit", "world.spawn_entity", {
    components: {
      "icicle.MeshRenderer": {
        mesh: "icicle.mesh:models/tri.glb#mesh/Tri",
        material: "icicle.material:m.imaterial",
      },
      "icicle.Transform": {},
    },
    sceneId: "tri",
  });
  // The Game Camera draws through forward+, not the Render Path that paints its own picture.
  await call("edit", "world.insert_components", {
    entity: "camera",
    components: { "icicle.Camera": { path: "icicle.forwardPlus" } },
  });
});

afterAll(async () => {
  await editor?.close();
  await rm(materialFile, { force: true });
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

/**
 * How many pixels of the viewport shown, or of the Game view in Play, are mostly of the channel `c`
 * (0 red, 1 green, 2 blue).
 */
async function pixelsOf(c: number, play = false): Promise<number> {
  const shot = decode(await (play ? ui.gameCanvas() : ui.viewportCanvas()).screenshot());
  let count = 0;
  for (let i = 0; i < shot.width * shot.height; i++) {
    const px = shot.data.slice(shot.channels * i, shot.channels * i + 3);
    if ((px[c] ?? 0) > 150 && [0, 1, 2].every((o) => o === c || (px[o] ?? 0) < 80)) count++;
  }
  return count;
}
/** The triangle covers this many pixels more than the grid's axes, which are red and blue. */
const triangle = 500;

const preview = () => page.getByRole("img", { name: "Preview of m.imaterial" });
const fileColor = async () =>
  (parseToml(await readFile(materialFile, "utf8")) as { params: { baseColorFactor: number[] } })
    .params.baseColorFactor;

/** Opens the Material in the asset panel and its base color's picker; resolves to the preview shown. */
async function openPicker(): Promise<Nullable<string>> {
  await ui.assetRow("m.imaterial").click();
  await preview().waitFor();
  await page.getByRole("button", { name: "baseColorFactor color" }).click();
  return preview().getAttribute("src");
}

/** Presses the pointer on the hue slider's red end and drags it to `hue`, still held. */
async function dragHue(hue: number): Promise<void> {
  const slider = page.getByRole("slider", { name: "Hue" });
  const box = (await slider.boundingBox()) as {
    x: number;
    y: number;
    width: number;
    height: number;
  };
  const y = box.y + box.height / 2;
  await page.mouse.move(box.x + 1, y);
  await page.mouse.down();
  await page.mouse.move(box.x + (box.width * hue) / 360, y, { steps: 10 });
}

test("dragging a Material's hue changes the viewport and the preview as it goes, and writes canonical TOML once let go", async () => {
  await expect.poll(() => pixelsOf(0)).toBeGreaterThan(triangle);
  const green = await pixelsOf(1);
  const before = await openPicker();
  await dragHue(120);
  await expect.poll(() => pixelsOf(1)).toBeGreaterThan(green + triangle);
  await expect.poll(() => preview().getAttribute("src")).not.toBe(before);
  expect(await readFile(materialFile, "utf8")).toBe(redMaterial);

  await page.mouse.up();
  await expect.poll(() => readFile(materialFile, "utf8")).not.toBe(redMaterial);
  const text = await readFile(materialFile, "utf8");
  expect(text.trimStart().startsWith("{")).toBe(false);
  expect((await fileColor())[1]).toBeGreaterThan(0.9);
  await page.keyboard.press("Escape");
});

test("in Play the same drag recolors the triangle in the Play App; after Stop the Edit App's Material is its file", async () => {
  await ui.command("Run").click();
  await expect.poll(ui.appShown).toEqual({ mode: "play", status: "running" });
  await expect.poll(() => pixelsOf(1, true)).toBeGreaterThan(triangle);
  const blue = await pixelsOf(2, true);
  await openPicker();
  await dragHue(240);
  await expect.poll(() => pixelsOf(2, true)).toBeGreaterThan(blue + triangle);
  await page.mouse.up();
  await expect.poll(async () => (await fileColor())[2]).toBeGreaterThan(0.9);
  await page.keyboard.press("Escape");

  await ui.command("Stop").click();
  await expect.poll(ui.appShown).toEqual({ mode: "edit", status: "running" });
  const info = (await call("edit", "asset.info", { ref: "icicle.material:m.imaterial" })) as {
    previewed?: true;
  };
  expect(info.previewed).toBeUndefined();
  await expect.poll(() => pixelsOf(2)).toBeGreaterThan(blue + triangle);
});
