import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  BUILTIN_THEMES,
  elevationStyle,
  oklch,
  resolveDesignTokens,
  type UiColor,
  type UiGradient,
  type UiNode,
  type UiShadow,
} from "@icicle-engine/ui";
import { describe, expect, test } from "vitest";
import { golden, shoot } from "./ui-shoot.ts";

const ink: UiNode["style"] = { position: "absolute" };

function channel(image: RgbaImage, x: number, y: number, c = 0): number {
  return image.data[(y * image.width + x) * 4 + c] as number;
}

/** Abramowitz and Stegun 7.1.26, within 1.5e-7 of erf. */
function erf(x: number): number {
  const t = 1 / (1 + 0.3275911 * Math.abs(x));
  const y =
    1 -
    ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) *
      t *
      Math.exp(-x * x);
  return x < 0 ? -y : y;
}

/** The coverage of the box `[x0, x1] x [y0, y1]` blurred by a Gaussian of `sigma`, at (x, y). */
function blurredBox(x: number, y: number, [x0, y0, x1, y1]: number[], sigma: number): number {
  const k = 1 / (sigma * Math.SQRT2);
  const along = (v: number, a: number, b: number) => 0.5 * (erf((v - a) * k) - erf((v - b) * k));
  return along(x, x0 as number, x1 as number) * along(y, y0 as number, y1 as number);
}

/** The mean of `count` pixels from (x, y) stepping by (dx, dy), which averages out the dither. */
function mean(image: RgbaImage, x: number, y: number, dx: number, dy: number, count: number) {
  let sum = 0;
  for (let i = 0; i < count; i++) sum += channel(image, x + i * dx, y + i * dy);
  return sum / count;
}

function onWhite(shadows: UiShadow[]): UiNode {
  return {
    key: "root",
    style: { width: "100%", height: "100%", background: [1, 1, 1, 1] },
    children: [
      {
        key: "card",
        style: { ...ink, left: 40, top: 40, width: 120, height: 60, shadows },
      },
    ],
  };
}

describe("UI shadows", () => {
  const black = [0, 0, 0, 1] as const;
  const sigma = 8;
  const card = [40, 40, 160, 100];

  test("a drop shadow's profile matches the Gaussian-blurred box outside both edges", async () => {
    const image = await shoot(
      () => onWhite([{ x: 0, y: 0, blur: 2 * sigma, spread: 0, color: black }]),
      200,
      140,
      1,
    );
    let worst = 0;
    for (let d = 0; d < 3 * sigma; d++) {
      // Above the top edge, around the middle column, and right of the right edge, mid-height.
      const top = 255 * (1 - blurredBox(100.5, 39.5 - d, card, sigma));
      const right = 255 * (1 - blurredBox(160.5 + d, 70.5, card, sigma));
      worst = Math.max(
        worst,
        Math.abs(mean(image, 92, 39 - d, 1, 0, 17) - top),
        Math.abs(mean(image, 160 + d, 66, 0, 1, 9) - right),
      );
    }
    expect(worst).toBeLessThanOrEqual(2);
    // The box itself is cut out: nothing darkens under it.
    expect(channel(image, 100, 70)).toBe(255);
  });

  test("an inset shadow's profile matches one minus the blurred box inside both edges", async () => {
    const image = await shoot(
      () => onWhite([{ x: 0, y: 0, blur: 2 * sigma, spread: 0, color: black, inset: true }]),
      200,
      140,
      1,
    );
    let worst = 0;
    for (let d = 0; d < 3 * sigma && d < 30; d++) {
      const top = 255 * blurredBox(100.5, 40.5 + d, card, sigma);
      const left = 255 * blurredBox(40.5 + d, 70.5, card, sigma);
      worst = Math.max(
        worst,
        Math.abs(mean(image, 92, 40 + d, 1, 0, 17) - top),
        Math.abs(mean(image, 40 + d, 66, 0, 1, 9) - left),
      );
    }
    expect(worst).toBeLessThanOrEqual(2);
    // Outside the box an inset shadow draws nothing.
    expect(channel(image, 100, 30)).toBe(255);
  });
});

describe("UI gradients", () => {
  const gray = (v: number) => [v, v, v, 1] as const;
  const red = [1, 0, 0, 1] as const;
  const blue = [0, 0, 1, 1] as const;
  const filled = (background: UiGradient, w: number, h: number): UiNode => ({
    key: "root",
    style: { width: "100%", height: "100%", background: [0, 0, 0, 1] },
    children: [
      {
        key: "fill",
        style: { ...ink, left: 0, top: 0, width: w, height: h, background },
      },
    ],
  });

  test("a subtle gradient leaves no flat band wider than 4 px after dithering", async () => {
    const image = await shoot(
      () =>
        filled(
          {
            kind: "linear",
            angle: 90,
            stops: [
              { offset: 0, color: gray(0.3) },
              { offset: 1, color: gray(0.34) },
            ],
          },
          256,
          64,
        ),
      256,
      64,
      1,
    );
    // Undithered, 10 steps over 256 px make bands about 25 px wide with identical column means.
    const means = Array.from({ length: 256 }, (_, x) => mean(image, x, 0, 0, 1, 64));
    let run = 1;
    let longest = 1;
    for (let x = 1; x < 256; x++) {
      run = means[x] === means[x - 1] ? run + 1 : 1;
      longest = Math.max(longest, run);
    }
    expect(longest).toBeLessThanOrEqual(4);
    expect(Math.abs((means[0] as number) - 0.3 * 255)).toBeLessThan(1.5);
    expect(Math.abs((means[255] as number) - 0.34 * 255)).toBeLessThan(1.5);
  });

  test("the midpoint of red to blue is Oklab's purple by default and sRGB's when asked", async () => {
    const stops = [
      { offset: 0, color: red },
      { offset: 1, color: blue },
    ];
    const at = async (space: "oklab" | "srgb") => {
      const image = await shoot(
        () => filled({ kind: "linear", angle: 90, space, stops }, 64, 8),
        64,
        8,
        1,
      );
      // The exact middle is between columns 31 and 32.
      return [0, 1, 2].map((c) => (channel(image, 31, 4, c) + channel(image, 32, 4, c)) / 2);
    };
    // Ottosson's Oklab red and blue, averaged.
    const l = (0.627955 + 0.452014) / 2;
    const a = (0.224863 - 0.032457) / 2;
    const b = (0.125846 - 0.311528) / 2;
    const purple = oklch(l, Math.hypot(a, b), (Math.atan2(b, a) * 180) / Math.PI + 360);
    const oklab = await at("oklab");
    const srgb = await at("srgb");
    const half = [127.5, 0, 127.5];
    for (let c = 0; c < 3; c++) {
      expect(Math.abs((oklab[c] as number) - (purple[c] as number) * 255)).toBeLessThan(3);
      expect(Math.abs((srgb[c] as number) - (half[c] as number))).toBeLessThan(3);
    }
  });

  test("a radial gradient holds its first stop at the center and its last past the radius", async () => {
    const image = await shoot(
      () =>
        filled(
          {
            kind: "radial",
            center: [0.5, 0.5],
            radius: [0.25, 0.25],
            space: "srgb",
            stops: [
              { offset: 0, color: red },
              { offset: 1, color: blue },
            ],
          },
          64,
          64,
        ),
      64,
      64,
      1,
    );
    // The pixel center sits 0.7 px from the gradient center, 4% of the way out.
    expect(channel(image, 32, 32, 0)).toBeGreaterThan(240);
    expect([channel(image, 2, 2, 0), channel(image, 2, 2, 2)]).toEqual([0, 255]);
  });
});

/** Black and white 2 px stripes under a chrome bar that blurs them; a red tag is drawn after it. */
function blurredStripes(barBackground: UiNode["style"]): UiNode {
  const stripes: UiNode[] = Array.from({ length: 40 }, (_, i) => ({
    key: `stripe-${i}`,
    style: { ...ink, left: i * 4, top: 0, width: 2, height: 80, background: [1, 1, 1, 1] },
  }));
  return {
    key: "root",
    style: { width: "100%", height: "100%", background: [0, 0, 0, 1] },
    children: [
      ...stripes,
      {
        key: "bar",
        style: {
          ...ink,
          left: 20,
          top: 20,
          width: 120,
          height: 40,
          radius: 8,
          backdropBlur: 12,
          ...barBackground,
        },
      },
      {
        key: "tag",
        style: { ...ink, left: 110, top: 30, width: 20, height: 20, background: [1, 0, 0, 1] },
      },
    ],
  };
}

describe("UI backdrop blur", () => {
  test("blurs the UI drawn before the box and not what is drawn after it", async () => {
    const image = await shoot(() => blurredStripes({}), 160, 80, 1);
    // Across the middle row the stripes average out to an even gray.
    const row = Array.from({ length: 60 }, (_, i) => channel(image, 40 + i, 40));
    expect(Math.max(...row) - Math.min(...row)).toBeLessThanOrEqual(8);
    expect(Math.abs((row[30] as number) - 128)).toBeLessThan(16);
    // The tag painted after the bar stays out of the snapshot: no red bleeds next to it.
    expect(Math.abs(channel(image, 106, 40, 0) - channel(image, 106, 40, 1))).toBeLessThanOrEqual(
      2,
    );
    // Outside the bar's rounded corner the stripes stay sharp.
    expect([channel(image, 20, 20), channel(image, 22, 20)]).toEqual([255, 0]);
  });
});

/** Elevation low, mid and high cards and an inset well, one row per built-in theme. */
function elevationSheet(): UiNode {
  const rows = BUILTIN_THEMES.map((theme, row): UiNode => {
    const t = resolveDesignTokens({ theme, density: "default", reduceMotion: false });
    const [r, g, b] = t.color.shadow.color;
    const card = (id: string, left: number, style: UiNode["style"]): UiNode => ({
      key: `${theme.id}-${id}`,
      style: {
        ...ink,
        left,
        top: 16,
        width: 32,
        height: 30,
        radius: t.radius.md,
        border: { width: 1, color: t.color.border.default },
        background: t.color.surface.overlay,
        ...style,
      },
    });
    return {
      key: theme.id,
      style: {
        ...ink,
        left: 0,
        top: row * 64,
        width: 176,
        height: 64,
        background: t.color.surface.panel,
      },
      children: [
        card("low", 8, elevationStyle(t, "low")),
        card("mid", 50, elevationStyle(t, "mid")),
        card("high", 92, elevationStyle(t, "high")),
        card("inset", 134, {
          background: t.color.surface.input,
          shadows: [{ x: 0, y: 1, blur: 3, spread: 0, color: [r, g, b, 0.4], inset: true }],
        }),
      ],
    };
  });
  return { key: "root", style: { width: "100%", height: "100%" }, children: rows };
}

const hues: UiColor[] = [
  [1, 0, 0, 1],
  [1, 1, 0, 1],
  [0, 1, 0, 1],
  [0, 1, 1, 1],
  [0, 0, 1, 1],
  [1, 0, 1, 1],
  [1, 0, 0, 1],
];

const gradients: UiNode = {
  key: "root",
  style: { width: "100%", height: "100%", background: [0.08, 0.09, 0.11, 1] },
  children: [
    {
      key: "linear",
      style: {
        ...ink,
        left: 4,
        top: 4,
        width: 72,
        height: 24,
        radius: 6,
        background: {
          kind: "linear",
          angle: 135,
          stops: [
            { offset: 0, color: [0.14, 0.67, 0.91, 1] },
            { offset: 1, color: [0.95, 0.55, 0.2, 1] },
          ],
        },
      },
    },
    {
      key: "radial",
      style: {
        ...ink,
        left: 84,
        top: 4,
        width: 72,
        height: 40,
        radius: 8,
        border: { width: 1, color: [1, 1, 1, 0.2] },
        background: {
          kind: "radial",
          center: [0.3, 0.3],
          radius: [0.9, 1.2],
          stops: [
            { offset: 0, color: [0.4, 0.45, 0.55, 1] },
            { offset: 0.6, color: [0.12, 0.13, 0.16, 1] },
            { offset: 1, color: [0.12, 0.13, 0.16, 0] },
          ],
        },
      },
    },
    {
      key: "hue",
      style: {
        ...ink,
        left: 4,
        top: 34,
        width: 72,
        height: 10,
        radius: 5,
        background: {
          kind: "linear",
          angle: 90,
          space: "srgb",
          stops: hues.map((color, i) => ({ offset: i / 6, color })),
        },
      },
    },
  ],
};

describe("UI effect goldens", () => {
  for (const s of [1, 1.5]) {
    test(`elevations and an inset well on all four themes at ${s}x`, async () => {
      const image = await shoot(() => elevationSheet(), 176 * s, 256 * s, s);
      expect((await expectGolden(image, golden(`ui-elevation-${s}x`))).status).toMatch(
        /match|updated/,
      );
    });

    test(`linear, radial and hue bar gradients at ${s}x`, async () => {
      const image = await shoot(() => gradients, 160 * s, 48 * s, s);
      expect((await expectGolden(image, golden(`ui-gradient-${s}x`))).status).toMatch(
        /match|updated/,
      );
    });

    test(`a translucent chrome bar over a blurred backdrop at ${s}x`, async () => {
      const bar: UiNode["style"] = {
        background: [0.12, 0.13, 0.16, 0.72],
        border: { width: 1, color: [1, 1, 1, 0.12] },
      };
      const image = await shoot(() => blurredStripes(bar), 160 * s, 80 * s, s);
      expect((await expectGolden(image, golden(`ui-backdrop-${s}x`))).status).toMatch(
        /match|updated/,
      );
    });
  }
});
