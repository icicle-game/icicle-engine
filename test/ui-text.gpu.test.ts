import { fileURLToPath } from "node:url";
import {
  createApp,
  createInspectionClient,
  type Host,
  InspectionPlugin,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { Renderer, RenderPlugins } from "@icicle-engine/render";
import {
  builtinTheme,
  ICON_NAMES,
  ICON_SIZES,
  type IconSize,
  icon,
  iconToneColor,
  resolveDesignTokens,
  type ThemeDefinition,
  type UiColor,
  type UiNode,
  UiPlugin,
  UiRuntime,
  type UiText,
  UiTree,
  uiHudCamera,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";

const golden = (name: string) => fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));

/** Shoots `root` as the HUD of a window `width` x `height` logical pixels at UI scale `s`. */
async function shoot(
  root: UiNode,
  width: number,
  height: number,
  s: number,
  frames = 1,
  onDevice?: (device: GPUDevice) => void,
): Promise<RgbaImage> {
  const images = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      images.set(path, { ...image, data: new Uint8Array(image.data) });
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host,
    configure: {
      "icicle.render": { width: Math.round(width * s), height: Math.round(height * s) },
    },
  });
  await app.start();
  app.world.spawn(...uiHudCamera(), [Transform, {}]);
  onDevice?.((app.world.resource(Renderer) as Renderer).session.device);
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi(
    "main",
    new UiTree(root, width, height, s),
  );
  const client = createInspectionClient(serveInspection(app));
  for (let i = 0; i < frames; i++) app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  const { path } = await client.call("render.screenshot", {});
  await app.dispose();
  return images.get(path) as RgbaImage;
}

const sample = "Hamburgefonstiv AV To 0123456789 中文排版，。「测试」";
const ramp: UiText["style"][] = [
  { family: "ui", size: 11, lineHeight: 16 },
  { family: "ui", size: 12, lineHeight: 16 },
  { family: "ui", size: 12, lineHeight: 16, weight: 500 },
  { family: "ui", size: 13, lineHeight: 20, weight: 600 },
  { family: "ui", size: 15, lineHeight: 20, weight: 600 },
  { family: "mono", size: 12, lineHeight: 16 },
];

/** The type ramp on a dark and on a light panel, side by side. */
function sheet(): UiNode {
  const panel = (id: string, left: number, bg: UiColor, fg: UiColor): UiNode => ({
    key: id,
    style: {
      position: "absolute",
      left,
      top: 0,
      width: 480,
      height: 120,
      background: bg,
      padding: [6, 8, 0, 8],
      flexDirection: "column",
    },
    children: ramp.map((style, i) => ({
      key: `${id}-${i}`,
      text: { content: sample, style },
      style: { height: style.lineHeight, color: fg },
    })),
  });
  return {
    key: "root",
    style: { width: "100%", height: "100%" },
    children: [
      panel("dark", 0, [0.09, 0.1, 0.12, 1], [0.9, 0.91, 0.93, 1]),
      panel("light", 480, [0.97, 0.97, 0.98, 1], [0.12, 0.13, 0.15, 1]),
    ],
  };
}

test.each([1, 1.25, 1.5, 2])("the type ramp renders as its golden at %sx", async (s) => {
  const image = await shoot(sheet(), 960, 120, s);
  const result = await expectGolden(image, golden(`ui-text-${s}x`), {
    threshold: 1 / 255,
    ratio: 0,
  });
  expect(result.status === "match" || result.status === "updated", JSON.stringify(result)).toBe(
    true,
  );
});

test("the same glyph in the same subpixel bin draws the same pixels wherever it lands", async () => {
  const label = (id: string, left: number): UiNode => ({
    key: id,
    text: { content: "Ag中", style: { family: "ui", size: 12, lineHeight: 16 } },
    style: { position: "absolute", left, top: 4, height: 16 },
  });
  // 4 logical pixels apart is 5 device pixels at 1.25x: both pens start on whole pixels.
  const root: UiNode = {
    key: "root",
    style: { width: "100%", height: "100%", background: [0, 0, 0, 1] },
    children: [label("a", 4), label("b", 44.8)],
  };
  const image = await shoot(root, 96, 24, 1.25);
  const crop = (x0: number) => {
    const rows: number[] = [];
    for (let y = 0; y < image.height; y++) {
      for (let x = x0; x < x0 + 45; x++) rows.push(image.data[(y * image.width + x) * 4] as number);
    }
    return rows;
  };
  const a = crop(5);
  expect(a.some((v) => v > 128)).toBe(true);
  expect(crop(56)).toEqual(a);
});

test("the atlas uploads each new glyph's own rectangle once, never a whole page", async () => {
  const uploads: string[] = [];
  await shoot(sheet(), 960, 120, 1, 3, (device) => {
    const write = device.queue.writeTexture.bind(device.queue);
    device.queue.writeTexture = (destination, data, layout, size) => {
      if (destination.texture.label === "icicle.ui.glyphAtlas") {
        const [w = 0, h = 0] = size as number[];
        expect(w * h).toBeLessThan(40 * 40);
        uploads.push(`${(destination.origin as number[]).join()} ${w}x${h}`);
      }
      write(destination, data, layout, size as GPUExtent3D);
    };
  });
  expect(uploads.length).toBeGreaterThan(50);
  expect(new Set(uploads).size).toBe(uploads.length);
});

const COLS = 27;
const ROWS = Math.ceil(ICON_NAMES.length / COLS);

/** Every icon at `size`, `COLS` to a row, from logical (8, top). */
function iconGrid(size: IconSize, top: number, cell = size + 8): UiNode[] {
  return ICON_NAMES.map((name, i) => ({
    ...icon(name, size),
    key: `${size}-${name}`,
    style: {
      position: "absolute",
      left: 8 + (i % COLS) * cell,
      top: top + Math.floor(i / COLS) * cell,
    },
  }));
}

const SHEET_W = 16 + COLS * 40;
const SHEET_H = 8 + ICON_SIZES.reduce((h, size) => h + ROWS * (size + 8) + 8, 0);

/** Every icon at every size tier on the theme's panel, in its default tone. */
function iconSheet(theme: ThemeDefinition, left: number): UiNode {
  const t = resolveDesignTokens({ theme, density: "default", reduceMotion: false });
  let top = 8;
  const children = ICON_SIZES.flatMap((size) => {
    const grid = iconGrid(size, top);
    top += ROWS * (size + 8) + 8;
    return grid;
  });
  return {
    key: theme.id,
    style: {
      position: "absolute",
      left,
      top: 0,
      width: SHEET_W,
      height: SHEET_H,
      background: t.color.surface.panel,
      color: iconToneColor(t, "default"),
    },
    children,
  };
}

test("the icon sheet renders as its golden, dark and light", async () => {
  const dark = builtinTheme("glacier") as ThemeDefinition;
  const light = builtinTheme("glacier-light") as ThemeDefinition;
  const root: UiNode = {
    key: "root",
    style: { width: "100%", height: "100%" },
    children: [iconSheet(dark, 0), iconSheet(light, SHEET_W)],
  };
  const image = await shoot(root, SHEET_W * 2, SHEET_H, 1);
  const result = await expectGolden(image, golden("ui-icons-1x"), { threshold: 1 / 255, ratio: 0 });
  expect(result.status === "match" || result.status === "updated", JSON.stringify(result)).toBe(
    true,
  );
});

test("icons in a translucent color are nowhere more opaque than the color", async () => {
  const tone: UiColor = [1, 1, 1, 0.5];
  const root: UiNode = {
    key: "root",
    style: { width: "100%", height: "100%", background: [0, 0, 0, 1], color: tone },
    children: [
      {
        key: "swatch",
        style: {
          position: "absolute",
          left: 0,
          top: 0,
          width: 4,
          height: 4,
          background: tone,
        },
      },
      ...iconGrid(16, 8, 24),
    ],
  };
  const image = await shoot(root, 16 + COLS * 24, 16 + ROWS * 24, 2);
  const swatch = image.data[(2 * image.width + 2) * 4] as number;
  let brightest = 0;
  for (let y = 16; y < image.height; y++) {
    for (let x = 0; x < image.width; x++) {
      brightest = Math.max(brightest, image.data[(y * image.width + x) * 4] as number);
    }
  }
  expect(swatch).toBeGreaterThan(100);
  // Full coverage somewhere, and never more than full coverage where strokes meet.
  expect(brightest).toBeGreaterThanOrEqual(swatch - 1);
  expect(brightest).toBeLessThanOrEqual(swatch + 1);
});
