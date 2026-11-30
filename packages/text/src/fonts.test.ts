import { createHash } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { expect, test } from "vitest";
import { fontsUrl } from "./index.ts";

interface Axis {
  min: number;
  default: number;
  max: number;
}

interface ManifestFont {
  file: string;
  family: string;
  sha256: string;
  bytes: number;
  axes: Record<string, Axis>;
  license: string;
}

const fontsDir = fontsUrl;
const manifest = JSON.parse(readFileSync(new URL("fonts.json", fontsDir), "utf8")) as {
  fonts: ManifestFont[];
};
const fontBytes = (file: string): Buffer => readFileSync(new URL(file, fontsDir));

function table(font: Buffer, tag: string): DataView {
  const count = font.readUInt16BE(4);
  for (let i = 0; i < count; i++) {
    const record = 12 + i * 16;
    if (font.toString("latin1", record, record + 4) === tag) {
      const offset = font.readUInt32BE(record + 8);
      return new DataView(font.buffer, font.byteOffset + offset, font.readUInt32BE(record + 12));
    }
  }
  throw new Error(`The font has no ${tag} table.`);
}

function fvarAxes(font: Buffer): Record<string, Axis> {
  const fvar = table(font, "fvar");
  const axesOffset = fvar.getUint16(4);
  const axisCount = fvar.getUint16(8);
  const axisSize = fvar.getUint16(10);
  const axes: Record<string, Axis> = {};
  for (let i = 0; i < axisCount; i++) {
    const at = axesOffset + i * axisSize;
    const tag = String.fromCharCode(...[0, 1, 2, 3].map((k) => fvar.getUint8(at + k)));
    const fixed = (o: number): number => fvar.getInt32(at + o) / 65536;
    axes[tag] = { min: fixed(4), default: fixed(8), max: fixed(12) };
  }
  return axes;
}

/** The code points of the Windows Unicode BMP (3, 1) format 4 subtable. */
function cmapCodePoints(font: Buffer): Set<number> {
  const cmap = table(font, "cmap");
  let sub = -1;
  for (let i = 0; i < cmap.getUint16(2); i++) {
    const record = 4 + i * 8;
    if (cmap.getUint16(record) === 3 && cmap.getUint16(record + 2) === 1) {
      sub = cmap.getUint32(record + 4);
    }
  }
  if (sub < 0 || cmap.getUint16(sub) !== 4)
    throw new Error("The font has no (3, 1) format 4 cmap.");
  const segCount = cmap.getUint16(sub + 6) / 2;
  const ends = sub + 14;
  const starts = ends + segCount * 2 + 2;
  const deltas = starts + segCount * 2;
  const rangeOffsets = deltas + segCount * 2;
  const points = new Set<number>();
  for (let s = 0; s < segCount; s++) {
    const end = cmap.getUint16(ends + s * 2);
    const delta = cmap.getUint16(deltas + s * 2);
    const rangeAt = rangeOffsets + s * 2;
    const rangeOffset = cmap.getUint16(rangeAt);
    for (let c = cmap.getUint16(starts + s * 2); c <= end && c !== 0xffff; c++) {
      const glyph =
        rangeOffset === 0
          ? (c + delta) & 0xffff
          : cmap.getUint16(rangeAt + rangeOffset + (c - cmap.getUint16(starts + s * 2)) * 2);
      if (glyph !== 0) points.add(c);
    }
  }
  return points;
}

/** GB2312's hanzi: rows 0xB0–0xF7, cells 0xA1–0xFE, minus the five empty cells closing row 0xD7. */
function gb2312Hanzi(): number[] {
  const decoder = new TextDecoder("gb2312", { fatal: true });
  const hanzi: number[] = [];
  for (let lead = 0xb0; lead <= 0xf7; lead++) {
    for (let trail = 0xa1; trail <= 0xfe; trail++) {
      if (lead === 0xd7 && trail >= 0xfa) continue;
      hanzi.push(decoder.decode(new Uint8Array([lead, trail])).codePointAt(0) ?? 0);
    }
  }
  return hanzi;
}

test("the manifest lists every bundled font file with its size and sha256", () => {
  const files = readdirSync(fontsDir).filter((f) => f.endsWith(".ttf"));
  expect(manifest.fonts.map((f) => f.file).sort()).toEqual(files.sort());
  for (const font of manifest.fonts) {
    const bytes = fontBytes(font.file);
    expect({ file: font.file, bytes: bytes.length, sha256: font.sha256 }).toEqual({
      file: font.file,
      bytes: font.bytes,
      sha256: createHash("sha256").update(bytes).digest("hex"),
    });
  }
});

const hasTable = (font: Buffer, tag: string): boolean =>
  Array.from({ length: font.readUInt16BE(4) }, (_, i) =>
    font.toString("latin1", 12 + i * 16, 16 + i * 16),
  ).includes(tag);

test("the manifest's axis ranges are the fonts' own, and static fonts have none", () => {
  for (const font of manifest.fonts) {
    const bytes = fontBytes(font.file);
    expect(hasTable(bytes, "fvar") ? fvarAxes(bytes) : {}, font.file).toEqual(font.axes);
  }
});

test("each font's license file is checked in", () => {
  for (const font of manifest.fonts) {
    expect(readFileSync(new URL(font.license, fontsDir), "utf8")).toMatch(
      /SIL OPEN FONT LICENSE Version 1\.1|ISC License/,
    );
  }
});

test("Noto Sans SC is limited to weights 400–600 and defaults to 400", () => {
  expect(fvarAxes(fontBytes("NotoSansSC-GB2312.ttf"))).toEqual({
    wght: { min: 400, default: 400, max: 600 },
  });
});

test("the CJK subset covers all 6763 GB2312 hanzi and no Latin letters", () => {
  const points = cmapCodePoints(fontBytes("NotoSansSC-GB2312.ttf"));
  const hanzi = gb2312Hanzi();
  expect(new Set(hanzi).size).toBe(6763);
  expect(hanzi.filter((c) => !points.has(c))).toEqual([]);
  expect(points.has("A".codePointAt(0) ?? 0)).toBe(false);
  expect(points.size).toBe(7617);
});
