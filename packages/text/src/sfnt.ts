/** Reads a few tables of an OpenType file (or one font of a collection) in JS, never trusting it. */

interface Table {
  readonly offset: number;
  readonly length: number;
}

/** The font's table directory, empty when the bytes are not an sfnt or `index` is out of range. */
function tables(bytes: Uint8Array, index: number): Map<string, Table> {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const found = new Map<string, Table>();
  try {
    let at = 0;
    if (view.getUint32(0) === 0x74746366 /* ttcf */) {
      if (index >= view.getUint32(8)) return found;
      at = view.getUint32(12 + index * 4);
    } else if (index !== 0) {
      return found;
    }
    const count = view.getUint16(at + 4);
    for (let i = 0; i < count; i++) {
      const record = at + 12 + i * 16;
      const tag = String.fromCharCode(...bytes.subarray(record, record + 4));
      const offset = view.getUint32(record + 8);
      const length = view.getUint32(record + 12);
      if (offset + length <= bytes.byteLength) found.set(tag, { offset, length });
    }
  } catch {
    // A truncated directory reads as the tables found so far.
  }
  return found;
}

/** How many fonts the file holds: a collection's count, else 1. */
export function sfntFontCount(bytes: Uint8Array): number {
  if (bytes.byteLength < 12) return 0;
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  return view.getUint32(0) === 0x74746366 ? view.getUint32(8) : 1;
}

/** Variation axes from `fvar` by tag, in user units; empty for a static font. */
export function sfntAxes(
  bytes: Uint8Array,
  index = 0,
): Record<string, { min: number; default: number; max: number }> {
  const fvar = tables(bytes, index).get("fvar");
  const axes: Record<string, { min: number; default: number; max: number }> = {};
  if (!fvar) return axes;
  const view = new DataView(bytes.buffer, bytes.byteOffset + fvar.offset, fvar.length);
  try {
    const first = view.getUint16(4);
    const count = view.getUint16(8);
    const size = view.getUint16(10);
    const fixed = (at: number) => view.getInt32(at) / 65536;
    for (let i = 0; i < count; i++) {
      const at = first + i * size;
      const tag = String.fromCharCode(...bytes.subarray(fvar.offset + at, fvar.offset + at + 4));
      axes[tag] = { min: fixed(at + 4), default: fixed(at + 8), max: fixed(at + 12) };
    }
  } catch {
    // Axes past the end of the table are left out.
  }
  return axes;
}

/** Whether the font's Unicode `cmap` (format 4 or 12) maps the code point to a glyph. */
export function sfntCovers(bytes: Uint8Array, index: number, codePoint: number): boolean {
  const cmap = tables(bytes, index).get("cmap");
  if (!cmap) return false;
  const view = new DataView(bytes.buffer, bytes.byteOffset + cmap.offset, cmap.length);
  try {
    const count = view.getUint16(2);
    for (let i = 0; i < count; i++) {
      const platform = view.getUint16(4 + i * 8);
      const encoding = view.getUint16(6 + i * 8);
      if (!(platform === 0 || (platform === 3 && (encoding === 1 || encoding === 10)))) continue;
      const at = view.getUint32(8 + i * 8);
      const format = view.getUint16(at);
      if (format === 12 && covers12(view, at, codePoint)) return true;
      if (format === 4 && codePoint <= 0xffff && covers4(view, at, codePoint)) return true;
    }
  } catch {
    // A subtable past the end of the table covers nothing.
  }
  return false;
}

function covers12(view: DataView, at: number, cp: number): boolean {
  const groups = view.getUint32(at + 12);
  for (let g = 0; g < groups; g++) {
    const start = view.getUint32(at + 16 + g * 12);
    const end = view.getUint32(at + 20 + g * 12);
    const glyph = view.getUint32(at + 24 + g * 12);
    if (cp >= start && cp <= end) return glyph + (cp - start) !== 0;
  }
  return false;
}

function covers4(view: DataView, at: number, cp: number): boolean {
  const segments = view.getUint16(at + 6) / 2;
  const ends = at + 14;
  const starts = ends + segments * 2 + 2;
  const deltas = starts + segments * 2;
  const ranges = deltas + segments * 2;
  for (let s = 0; s < segments; s++) {
    if (cp > view.getUint16(ends + s * 2)) continue;
    const start = view.getUint16(starts + s * 2);
    if (cp < start) return false;
    const delta = view.getInt16(deltas + s * 2);
    const range = view.getUint16(ranges + s * 2);
    if (range === 0) return ((cp + delta) & 0xffff) !== 0;
    const glyph = view.getUint16(ranges + s * 2 + range + (cp - start) * 2);
    return glyph !== 0 && ((glyph + delta) & 0xffff) !== 0;
  }
  return false;
}
