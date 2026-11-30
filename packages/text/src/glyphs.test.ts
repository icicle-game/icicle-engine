import { readFileSync, writeFileSync } from "node:fs";
import { crc32, deflateSync } from "node:zlib";
import { expect, test } from "vitest";
import {
  glyphGolden,
  goldenFamilies,
  goldenScales,
  goldenSizes,
  goldenWeights,
  sampleText,
} from "./glyph-golden.ts";
import { loadTextEngine, type TextEngine } from "./index.ts";

const engine = await loadTextEngine();

test("every sample glyph renders byte for byte as the golden records", async () => {
  const golden = await glyphGolden(engine);
  expect(Object.keys(golden)).toHaveLength(384);
  await expect(`${JSON.stringify(golden, null, 2)}\n`).toMatchFileSnapshot(
    "../test/golden/glyphs.json",
  );
});

test("each subpixel bin moves the coverage", () => {
  const [g] = engine.shape("l", { family: "ui", size: 12 });
  const bins = [0, 1, 2, 3].map((bin) =>
    engine.rasterize(g?.instance as number, g?.glyph as number, 12 * 64, bin).coverage.join(),
  );
  expect(new Set(bins).size).toBe(4);
});

test("a sample sheet per scale is written next to the golden for people to look at", () => {
  for (const scale of goldenScales) {
    const url = new URL(`../test/golden/sample@${scale}x.png`, import.meta.url);
    const png = encodeGray(sampleSheet(engine, scale));
    let current: Uint8Array = new Uint8Array();
    try {
      current = readFileSync(url);
    } catch {}
    if (!Buffer.from(png).equals(current)) writeFileSync(url, png);
    expect(readFileSync(url).equals(png)).toBe(true);
  }
});

interface Gray {
  width: number;
  height: number;
  data: Uint8Array;
}

/** Every family × weight × size of the sample at one scale, laid out the way the UI places text. */
function sampleSheet(engine: TextEngine, s: number): Gray {
  const lines = goldenFamilies.flatMap((family) =>
    goldenWeights.flatMap((weight) =>
      goldenSizes.map(([size, lineHeight]) => ({ family, weight, size, lineHeight })),
    ),
  );
  const margin = 8;
  const width = Math.round(560 * s);
  const height = Math.round((lines.reduce((h, l) => h + l.lineHeight, 0) + 2 * margin) * s);
  const data = new Uint8Array(width * height).fill(255);
  let top = margin;
  for (const { family, weight, size, lineHeight } of lines) {
    const glyphs = engine.shape(sampleText, { family, size, weight });
    const primary = engine.metrics(glyphs[0]?.instance as number);
    const ascender = primary.ascender / primary.upem;
    const descender = primary.descender / primary.upem;
    const baseline = Math.round(
      (top + (lineHeight - (ascender + descender) * size) / 2 + ascender * size) * s,
    );
    let pen = margin * s;
    for (const g of glyphs) {
      const unit = (size * s) / engine.metrics(g.instance).upem;
      const x = pen + g.xOffset * unit;
      let whole = Math.floor(x);
      let bin = Math.round((x - whole) * 4);
      if (bin === 4) {
        whole += 1;
        bin = 0;
      }
      const r = engine.rasterize(g.instance, g.glyph, Math.round(size * s * 64), bin);
      const left = whole + r.left;
      const y0 = baseline - r.top - Math.round(g.yOffset * unit);
      for (let y = 0; y < r.height; y++) {
        for (let x1 = 0; x1 < r.width; x1++) {
          const px = left + x1;
          const py = y0 + y;
          if (px < 0 || py < 0 || px >= width || py >= height) continue;
          const ink = 255 - (r.coverage[y * r.width + x1] as number);
          data[py * width + px] = Math.min(data[py * width + px] as number, ink);
        }
      }
      pen += g.xAdvance * unit;
    }
    top += lineHeight;
  }
  return { width, height, data };
}

function encodeGray({ width, height, data }: Gray): Uint8Array {
  const chunk = (type: string, body: Uint8Array): Buffer => {
    const out = Buffer.alloc(12 + body.length);
    out.writeUInt32BE(body.length, 0);
    out.write(type, 4, "latin1");
    out.set(body, 8);
    out.writeUInt32BE(crc32(out.subarray(4, 8 + body.length)), 8 + body.length);
    return out;
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header.set([8, 0, 0, 0, 0], 8);
  const rows = new Uint8Array((width + 1) * height);
  for (let y = 0; y < height; y++) {
    rows.set(data.subarray(y * width, (y + 1) * width), y * (width + 1) + 1);
  }
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk("IHDR", header),
    chunk("IDAT", deflateSync(rows)),
    chunk("IEND", new Uint8Array()),
  ]);
}
