import { createHash } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { parseToml } from "@icicle-engine/core";
import { fontsUrl } from "@icicle-engine/text";
import { expect, test } from "vitest";
import {
  ICON_CODEPOINT_BASE,
  ICON_FONT_SHA256,
  ICON_NAMES,
  ICON_SIZE_STRIDE,
  ICON_SIZES,
} from "./icon-names.generated.ts";

const UPM = 1920;
const assetsUrl = new URL("../../assets/icons/", import.meta.url);
const manifest = parseToml(readFileSync(new URL("icons.toml", assetsUrl), "utf8")) as {
  icons: Record<string, { lucide?: string; custom?: string; fill?: boolean }>;
};
const font = readFileSync(new URL("icicle-icons.ttf", fontsUrl));

function table(tag: string): DataView {
  for (let i = 0; i < font.readUInt16BE(4); i++) {
    const record = 12 + i * 16;
    if (font.toString("latin1", record, record + 4) === tag) {
      const offset = font.readUInt32BE(record + 8);
      return new DataView(font.buffer, font.byteOffset + offset, font.readUInt32BE(record + 12));
    }
  }
  throw new Error(`The font has no ${tag} table.`);
}

/** Code point → glyph id from the Windows full-repertoire (3, 10) format 12 subtable. */
function cmap12(): Map<number, number> {
  const cmap = table("cmap");
  for (let i = 0; i < cmap.getUint16(2); i++) {
    const record = 4 + i * 8;
    if (cmap.getUint16(record) !== 3 || cmap.getUint16(record + 2) !== 10) continue;
    const sub = cmap.getUint32(record + 4);
    const map = new Map<number, number>();
    for (let g = 0; g < cmap.getUint32(sub + 12); g++) {
      const at = sub + 16 + g * 12;
      const start = cmap.getUint32(at);
      for (let c = start; c <= cmap.getUint32(at + 4); c++) {
        map.set(c, cmap.getUint32(at + 8) + c - start);
      }
    }
    return map;
  }
  throw new Error("The font has no (3, 10) cmap.");
}

interface Glyph {
  bounds: { xMin: number; yMin: number; xMax: number; yMax: number };
  /** Contours flattened to closed polylines in font units. */
  contours: [number, number][][];
}

function glyph(id: number): Glyph {
  const longLoca = table("head").getInt16(50) === 1;
  const loca = table("loca");
  const at = (i: number): number => (longLoca ? loca.getUint32(i * 4) : loca.getUint16(i * 2) * 2);
  const glyf = table("glyf");
  const start = at(id);
  if (at(id + 1) === start) return { bounds: { xMin: 0, yMin: 0, xMax: 0, yMax: 0 }, contours: [] };
  const g = new DataView(glyf.buffer, glyf.byteOffset + start, at(id + 1) - start);
  const contourCount = g.getInt16(0);
  if (contourCount < 0) throw new Error(`Glyph ${id} is a composite.`);
  const bounds = {
    xMin: g.getInt16(2),
    yMin: g.getInt16(4),
    xMax: g.getInt16(6),
    yMax: g.getInt16(8),
  };
  const ends = Array.from({ length: contourCount }, (_, i) => g.getUint16(10 + i * 2));
  const pointCount = (ends.at(-1) ?? -1) + 1;
  let p = 10 + contourCount * 2;
  p += 2 + g.getUint16(p);
  const flags: number[] = [];
  while (flags.length < pointCount) {
    const flag = g.getUint8(p++);
    flags.push(flag);
    if (flag & 8) for (let r = g.getUint8(p++); r > 0; r--) flags.push(flag);
  }
  const coords = (short: number, same: number): number[] => {
    let v = 0;
    return flags.map((flag) => {
      if (flag & short) v += flag & same ? g.getUint8(p++) : -g.getUint8(p++);
      else if (!(flag & same)) {
        v += g.getInt16(p);
        p += 2;
      }
      return v;
    });
  };
  const xs = coords(2, 16);
  const ys = coords(4, 32);
  const contours = ends.map((end, c) => {
    const first = c === 0 ? 0 : (ends[c - 1] ?? 0) + 1;
    const pts = xs.slice(first, end + 1).map((x, i) => ({
      x,
      y: ys[first + i] ?? 0,
      on: ((flags[first + i] ?? 0) & 1) === 1,
    }));
    return flattenQuadratic(pts);
  });
  return { bounds, contours };
}

function flattenQuadratic(pts: { x: number; y: number; on: boolean }[]): [number, number][] {
  const n = pts.length;
  const startAt = pts.findIndex((q) => q.on);
  const ring = startAt < 0 ? pts : [...pts.slice(startAt), ...pts.slice(0, startAt)];
  const out: [number, number][] = [];
  const first = ring[0] ?? { x: 0, y: 0, on: true };
  let cur = first.on ? first : midpoint(ring[n - 1] ?? first, first);
  out.push([cur.x, cur.y]);
  for (let i = 1; i <= n; i++) {
    const q = ring[i % n] ?? first;
    if (q.on) {
      out.push([q.x, q.y]);
      cur = q;
      continue;
    }
    const next = ring[(i + 1) % n] ?? first;
    const end = next.on ? next : midpoint(q, next);
    for (let s = 1; s <= 16; s++) {
      const t = s / 16;
      out.push([
        (1 - t) * (1 - t) * cur.x + 2 * t * (1 - t) * q.x + t * t * end.x,
        (1 - t) * (1 - t) * cur.y + 2 * t * (1 - t) * q.y + t * t * end.y,
      ]);
    }
    cur = end;
    if (next.on) i++;
  }
  return out;
}

const midpoint = (a: { x: number; y: number }, b: { x: number; y: number }) => ({
  x: (a.x + b.x) / 2,
  y: (a.y + b.y) / 2,
  on: true,
});

/** The largest |non-zero winding number| over scanlines across the glyph; 2 or more means overlap. */
function maxWinding({ contours, bounds }: Glyph): number {
  const step = 3;
  const rows = Math.ceil((bounds.yMax - bounds.yMin) / step) + 1;
  const crossings: [number, number][][] = Array.from({ length: rows }, () => []);
  const rowY = (k: number): number => bounds.yMin + (k + 0.37) * step;
  for (const contour of contours) {
    for (let i = 0; i < contour.length; i++) {
      const [x0, y0] = contour[i] ?? [0, 0];
      const [x1, y1] = contour[(i + 1) % contour.length] ?? [0, 0];
      if (y0 === y1) continue;
      const lo = Math.min(y0, y1);
      const hi = Math.max(y0, y1);
      for (let k = Math.max(0, Math.ceil((lo - bounds.yMin) / step - 0.37)); k < rows; k++) {
        const y = rowY(k);
        if (y >= hi) break;
        if (y < lo) continue;
        crossings[k]?.push([x0 + ((y - y0) / (y1 - y0)) * (x1 - x0), y1 > y0 ? 1 : -1]);
      }
    }
  }
  let max = 0;
  for (const row of crossings) {
    row.sort((a, b) => a[0] - b[0]);
    let winding = 0;
    for (const [, dir] of row) {
      winding += dir;
      max = Math.max(max, Math.abs(winding));
    }
  }
  return max;
}

const svgNames = (dir: string): string[] =>
  readdirSync(new URL(`${dir}/`, assetsUrl))
    .filter((f) => f.endsWith(".svg"))
    .map((f) => f.slice(0, -4))
    .sort();
const sources = (kind: "lucide" | "custom"): string[] =>
  [...new Set(Object.values(manifest.icons).flatMap((i) => i[kind] ?? []))].sort();
const cmap = cmap12();
const glyphIdFor = (name: string, size: number): number =>
  cmap.get(
    ICON_CODEPOINT_BASE +
      ICON_SIZES.indexOf(size as never) * ICON_SIZE_STRIDE +
      ICON_NAMES.indexOf(name as never),
  ) ?? 0;

test("the generated Icon Names are the manifest's, in alphabetical order", () => {
  expect(ICON_NAMES.length).toBe(134);
  expect([...ICON_NAMES]).toEqual(Object.keys(manifest.icons).sort());
  expect(ICON_SIZES).toEqual([12, 14, 16, 20, 32]);
});

test("exactly the SVGs the manifest uses are checked in, with the Lucide license", () => {
  expect(svgNames("lucide")).toEqual(sources("lucide"));
  expect(svgNames("custom")).toEqual(sources("custom"));
  expect(sources("lucide")).toHaveLength(124);
  const license = readFileSync(new URL("lucide/LICENSE", assetsUrl), "utf8");
  expect(license).toContain("ISC License");
  expect(readFileSync(new URL("../LICENSES/Lucide-ISC.txt", fontsUrl), "utf8")).toBe(license);
});

test("the font is the one the name table was generated with", () => {
  const fonts = JSON.parse(readFileSync(new URL("fonts.json", fontsUrl), "utf8")) as {
    fonts: { file: string; sha256: string; hinting: string }[];
  };
  const entry = fonts.fonts.find((f) => f.file === "icicle-icons.ttf");
  expect(entry?.sha256).toBe(ICON_FONT_SHA256);
  expect(entry?.hinting).toBe("none");
  expect(createHash("sha256").update(font).digest("hex")).toBe(ICON_FONT_SHA256);
});

test("the font is at most 256 KB", () => {
  expect(font.length).toBeLessThanOrEqual(256 * 1024);
});

test("every Icon Name has its own glyph at every size tier and nothing else is mapped", () => {
  const ids = ICON_SIZES.flatMap((size) => ICON_NAMES.map((name) => glyphIdFor(name, size)));
  expect(ids.filter((id) => id === 0)).toEqual([]);
  expect(new Set(ids).size).toBe(ICON_NAMES.length * ICON_SIZES.length);
  expect(cmap.size).toBe(ids.length);
});

test("every glyph is a non-empty outline inside the em box with no overlapping contours", () => {
  const problems: string[] = [];
  for (const size of ICON_SIZES) {
    for (const name of ICON_NAMES) {
      const g = glyph(glyphIdFor(name, size));
      // The outline itself, not the header bounds, which include off-curve control points.
      const xs = g.contours.flat().map((p) => p[0]);
      const ys = g.contours.flat().map((p) => p[1]);
      if (g.contours.length === 0) problems.push(`${name}.${size} is empty`);
      else if (Math.min(...xs, ...ys) < 0 || Math.max(...xs, ...ys) > UPM)
        problems.push(`${name}.${size} leaves the em box`);
      else if (maxWinding(g) > 1) problems.push(`${name}.${size} has overlapping contours`);
    }
  }
  expect(problems).toEqual([]);
});

test("each size tier strokes at its fixed logical-pixel width", () => {
  // `remove` is one horizontal line, so its height is the stroke width; 80 font units per grid unit.
  const heights = ICON_SIZES.map((size) => {
    const { yMin, yMax } = glyph(glyphIdFor("remove", size)).bounds;
    return yMax - yMin;
  });
  // 1.25, 1.25, 1.5, 1.5 and 2 px strokes at 12, 14, 16, 20 and 32 px.
  const expected = [200, 171.4, 180, 144, 120];
  expect(heights.map((h, i) => Math.abs(h - (expected[i] ?? 0)) <= 1)).toEqual(
    ICON_SIZES.map(() => true),
  );
});

test("filled icons cover their interior", () => {
  // The stroked circle at 16 has two contours (a ring); filled it is a single disc.
  expect(manifest.icons.record?.fill).toBe(true);
  expect(glyph(glyphIdFor("record", 16)).contours).toHaveLength(1);
});
