import type { RgbaImage } from "@icicle-engine/host-node";
import { expectGolden } from "@icicle-engine/host-node";
import type { UiNode } from "@icicle-engine/ui";
import { describe, expect, test } from "vitest";
import { golden, shoot } from "./ui-shoot.ts";

const scales = [1, 1.5] as const;
const ink: UiNode["style"] = { position: "absolute" };

function scene(children: UiNode[]): UiNode {
  return {
    key: "root",
    style: { width: "100%", height: "100%", background: [0.08, 0.09, 0.11, 1] },
    children,
  };
}

function channel(image: RgbaImage, x: number, y: number, c = 0): number {
  return image.data[(y * image.width + x) * 4 + c] as number;
}

describe("UI renderer primitives", () => {
  const rects = scene([
    {
      key: "corners",
      style: {
        ...ink,
        left: 4,
        top: 4,
        width: 34,
        height: 26,
        radius: [0, 4, 11, 2],
        border: { width: [1, 2, 3, 4], color: [0.95, 0.95, 0.98, 1] },
        background: [0.2, 0.45, 0.9, 1],
      },
    },
    {
      key: "focused",
      style: {
        ...ink,
        left: 44,
        top: 6,
        width: 32,
        height: 22,
        radius: 6,
        border: { width: 1, color: [1, 1, 1, 0.3] },
        background: [0.85, 0.45, 0.2, 1],
        outline: { width: 2, offset: 1, color: [0.45, 0.75, 1, 1] },
      },
    },
    {
      key: "pill",
      style: {
        ...ink,
        left: 4.3,
        top: 36.6,
        width: 72.4,
        height: 19,
        radius: 999,
        border: { width: 1, color: [0.6, 0.65, 0.7, 1] },
        background: [0.16, 0.17, 0.2, 1],
      },
    },
  ]);

  for (const s of scales) {
    test(`per-corner radii, per-side borders and outlines at ${s}x`, async () => {
      const image = await shoot(() => rects, 80 * s, 60 * s, s);
      expect((await expectGolden(image, golden(`ui-rect-${s}x`))).status).toMatch(/match|updated/);
    });
  }

  test("rounded corner edge pixels match the analytic coverage at 1.5x", async () => {
    const s = 1.5;
    const image = await shoot(
      () => ({
        key: "root",
        style: { width: "100%", height: "100%", background: [0, 0, 0, 1] },
        children: [
          {
            key: "disc",
            style: {
              ...ink,
              left: 2,
              top: 2,
              width: 40,
              height: 40,
              radius: 10,
              background: [1, 1, 1, 1],
            },
          },
        ],
      }),
      66,
      66,
      s,
    );
    // Device box 3..63 with a 15 px radius; the top-left corner's center is (18, 18).
    let worst = 0;
    for (let y = 0; y < 20; y++) {
      for (let x = 0; x < 20; x++) {
        const px = x + 0.5;
        const py = y + 0.5;
        const d = px < 18 && py < 18 ? Math.hypot(px - 18, py - 18) - 15 : Math.max(3 - px, 3 - py);
        const expected = Math.round(Math.min(1, Math.max(0, 0.5 - d)) * 255);
        worst = Math.max(worst, Math.abs(channel(image, x, y) - expected));
      }
    }
    expect(worst).toBeLessThanOrEqual(2);
  });

  const hairlines = scene([
    {
      key: "rule",
      style: {
        ...ink,
        left: 2,
        top: 10.3,
        width: 30,
        height: 8,
        border: { width: [1, 0, 0, 0], color: [1, 1, 1, 1] },
      },
    },
    {
      key: "lines",
      style: { ...ink, left: 0, top: 0, width: 60, height: 40 },
      vectorPaths: [
        {
          points: [
            [36, 10.3],
            [56, 10.3],
          ],
          width: 1,
          cap: "butt",
          color: [1, 1, 1, 1],
        },
        {
          points: [
            [20.2, 22],
            [20.2, 38],
          ],
          width: 1,
          cap: "butt",
          color: [1, 1, 1, 1],
        },
      ],
    },
  ]);

  test("a 1 px border and 1 px lines are exactly one full device-pixel row or column at 1.5x", async () => {
    const s = 1.5;
    const image = await shoot(() => hairlines, 60 * s, 40 * s, s);
    const background = channel(image, 1, 1);
    // The border's top edge rounds to row 15; the horizontal line's center lands on row 15 too.
    for (const x of [10, 70]) {
      expect([14, 15, 16].map((y) => channel(image, x, y))).toEqual([background, 255, background]);
    }
    // The vertical line at 30.3 device px is centered on column 30.
    expect([29, 30, 31].map((x) => channel(image, x, 45))).toEqual([background, 255, background]);
  });

  for (const s of scales) {
    test(`hairlines at ${s}x`, async () => {
      const image = await shoot(() => hairlines, 60 * s, 40 * s, s);
      expect((await expectGolden(image, golden(`ui-hairline-${s}x`))).status).toMatch(
        /match|updated/,
      );
    });
  }

  const clipped = scene([
    {
      key: "island",
      style: {
        ...ink,
        left: 6,
        top: 6,
        width: 48,
        height: 40,
        radius: 12,
        overflow: "clip",
        background: [0.2, 0.22, 0.26, 1],
      },
      children: [
        {
          key: "content",
          style: {
            ...ink,
            left: -10,
            top: -10,
            width: 80,
            height: 30,
            background: [0.9, 0.75, 0.2, 1],
          },
        },
        {
          key: "row",
          style: {
            ...ink,
            left: 0,
            top: 28,
            width: 48,
            height: 20,
            background: [0.3, 0.6, 1, 1],
          },
        },
      ],
    },
  ]);

  for (const s of scales) {
    test(`rounded clipping at ${s}x`, async () => {
      const image = await shoot(() => clipped, 60 * s, 52 * s, s);
      const background = channel(image, 0, 0);
      // Just inside the island's rounded top-left corner box but outside its arc.
      expect(channel(image, Math.floor(7 * s), Math.floor(7 * s))).toBe(background);
      // Well inside: the yellow content and, at the rounded bottom, the blue row.
      expect(channel(image, Math.floor(30 * s), Math.floor(10 * s))).toBeGreaterThan(200);
      expect(channel(image, Math.floor(7 * s), Math.floor(45 * s), 2)).toBe(
        channel(image, 0, 0, 2),
      );
      expect((await expectGolden(image, golden(`ui-clip-${s}x`))).status).toMatch(/match|updated/);
    });
  }

  const strokes = scene([
    {
      key: "paths",
      style: { ...ink, left: 0, top: 0, width: 80, height: 48 },
      vectorPaths: [
        {
          points: [
            [6, 40],
            [24, 8],
            [42, 40],
          ],
          width: 2,
          color: [1, 0.45, 0.25, 1],
        },
        {
          points: [
            [46, 40],
            [52, 4],
            [62, 24],
            [72, 44],
            [76, 8],
          ],
          width: 1.5,
          curve: "quadratic",
          color: [0.45, 0.8, 1, 1],
        },
      ],
    },
  ]);

  for (const s of scales) {
    test(`segments and quadratic Beziers at ${s}x`, async () => {
      const image = await shoot(() => strokes, 80 * s, 48 * s, s);
      expect((await expectGolden(image, golden(`ui-stroke-${s}x`))).status).toMatch(
        /match|updated/,
      );
    });
  }

  test("an image drawn at its own device size is byte-identical to its texture", async () => {
    const size = 16;
    const texels = new Uint8Array(size * size * 4);
    for (let i = 0; i < size * size; i++) {
      texels.set([(i * 37) % 256, (i * 91) % 256, (i * 13) % 256, 255], i * 4);
    }
    const image = await shoot(
      (device) => {
        const texture = device.createTexture({
          size: [size, size],
          format: "rgba8unorm",
          usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
        });
        device.queue.writeTexture({ texture }, texels, { bytesPerRow: size * 4 }, [size, size]);
        return scene([
          {
            key: "image",
            image: { source: { texture } },
            style: { ...ink, left: 4, top: 4, width: size / 2, height: size / 2 },
          },
        ]);
      },
      40,
      40,
      2,
    );
    for (let y = 0; y < size; y++) {
      for (let x = 0; x < size; x++) {
        const at = ((y + 8) * image.width + x + 8) * 4;
        expect([...image.data.subarray(at, at + 4)]).toEqual([
          ...texels.subarray((y * size + x) * 4, (y * size + x) * 4 + 4),
        ]);
      }
    }
  });
});
