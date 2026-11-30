import type { ShapedGlyph, TextEngine } from "./engine.ts";

/** The sample text of the glyph golden: Latin, kerning pairs, digits, hanzi and CJK punctuation. */
export const sampleText = "Hamburgefonstiv AV To 0123456789 中文排版，。「测试」";
export const goldenFamilies: readonly string[] = ["ui", "mono"];
export const goldenWeights: readonly number[] = [400, 500, 600];
/** The type ramp's sizes with their line heights, in logical pixels. */
export const goldenSizes: readonly (readonly [size: number, lineHeight: number])[] = [
  [11, 16],
  [12, 16],
  [13, 20],
  [15, 20],
];
export const goldenScales: readonly number[] = [1, 1.25, 1.5, 2];

/**
 * The sha256 of every (family, weight, size, scale, subpixel bin) of the sample: its shaped glyph
 * ids, clusters and advances, then each glyph's bitmap header and coverage.
 */
export async function glyphGolden(engine: TextEngine): Promise<Record<string, string>> {
  const golden: Record<string, string> = {};
  for (const family of goldenFamilies) {
    for (const weight of goldenWeights) {
      for (const [size] of goldenSizes) {
        const glyphs = engine.shape(sampleText, { family, size, weight });
        for (const scale of goldenScales) {
          for (let bin = 0; bin < 4; bin++) {
            const key = `${family} ${weight} ${size}px @${scale}x bin ${bin}`;
            golden[key] = await sha256(record(engine, glyphs, Math.round(size * scale * 64), bin));
          }
        }
      }
    }
  }
  return golden;
}

function record(
  engine: TextEngine,
  glyphs: readonly ShapedGlyph[],
  size26_6: number,
  bin: number,
): Uint8Array {
  const parts: Uint8Array[] = [];
  for (const g of glyphs) {
    const r = engine.rasterize(g.instance, g.glyph, size26_6, bin);
    const ints = [g.glyph, g.cluster, g.xAdvance, g.xOffset, g.yOffset];
    parts.push(new Uint8Array(Int32Array.from([...ints, r.width, r.height, r.left, r.top]).buffer));
    parts.push(r.coverage);
  }
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let at = 0;
  for (const p of parts) {
    out.set(p, at);
    at += p.length;
  }
  return out;
}

async function sha256(bytes: Uint8Array): Promise<string> {
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes as BufferSource));
  return Array.from(digest, (b) => b.toString(16).padStart(2, "0")).join("");
}
