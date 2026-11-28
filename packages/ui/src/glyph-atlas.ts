import type { Nullable, Optional } from "@icicle-engine/core";

/** Rasterized single-channel alpha bitmap for one glyph at a specific pixel size. */
export interface RasterizedGlyph {
  readonly width: number;
  readonly height: number;
  readonly advance: number;
  readonly bearingX: number;
  readonly bearingY: number;
  readonly alpha: Uint8Array;
}

/** Custom glyph rasterizer callback (e.g., native font engine or Canvas2D override). */
export type GlyphRasterizer = (codePoint: number, fontSize: number) => RasterizedGlyph;

/** Packed glyph metrics and normalized UV coordinates inside a `GlyphAtlas`. */
export interface GlyphEntry {
  readonly codePoint: number;
  readonly fontSize: number;
  readonly width: number;
  readonly height: number;
  readonly advance: number;
  readonly bearingX: number;
  readonly bearingY: number;
  readonly u0: number;
  readonly v0: number;
  readonly u1: number;
  readonly v1: number;
}

export interface GlyphAtlasOptions {
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly fontFamily?: Optional<string>;
  readonly rasterizer?: Optional<GlyphRasterizer>;
}

/**
 * Compact 5x7 monochrome bitmap font for printable ASCII (0x20..0x7E). Each character is 7 rows
 * stored as 5-bit masks (MSB = leftmost column).
 */
const ASCII_5X7: Readonly<Record<number, readonly number[]>> = {
  32: [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], // ' '
  33: [0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04], // '!'
  34: [0x0a, 0x0a, 0x0a, 0x00, 0x00, 0x00, 0x00], // '"'
  35: [0x0a, 0x0a, 0x1f, 0x0a, 0x1f, 0x0a, 0x0a], // '#'
  36: [0x04, 0x0f, 0x14, 0x0e, 0x05, 0x1e, 0x04], // '$'
  37: [0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03], // '%'
  38: [0x0c, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0d], // '&'
  39: [0x06, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00], // '''
  40: [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02], // '('
  41: [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08], // ')'
  42: [0x00, 0x04, 0x15, 0x0e, 0x15, 0x04, 0x00], // '*'
  43: [0x00, 0x04, 0x04, 0x1f, 0x04, 0x04, 0x00], // '+'
  44: [0x00, 0x00, 0x00, 0x00, 0x06, 0x04, 0x08], // ','
  45: [0x00, 0x00, 0x00, 0x1f, 0x00, 0x00, 0x00], // '-'
  46: [0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x06], // '.'
  47: [0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x00], // '/'
  48: [0x0e, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0e], // '0'
  49: [0x04, 0x0c, 0x04, 0x04, 0x04, 0x04, 0x0e], // '1'
  50: [0x0e, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1f], // '2'
  51: [0x1f, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0e], // '3'
  52: [0x02, 0x06, 0x0a, 0x12, 0x1f, 0x02, 0x02], // '4'
  53: [0x1f, 0x10, 0x1e, 0x01, 0x01, 0x11, 0x0e], // '5'
  54: [0x06, 0x08, 0x10, 0x1e, 0x11, 0x11, 0x0e], // '6'
  55: [0x1f, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08], // '7'
  56: [0x0e, 0x11, 0x11, 0x0e, 0x11, 0x11, 0x0e], // '8'
  57: [0x0e, 0x11, 0x11, 0x0f, 0x01, 0x02, 0x0c], // '9'
  58: [0x00, 0x06, 0x06, 0x00, 0x06, 0x06, 0x00], // ':'
  59: [0x00, 0x06, 0x06, 0x00, 0x06, 0x04, 0x08], // ';'
  60: [0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02], // '<'
  61: [0x00, 0x00, 0x1f, 0x00, 0x1f, 0x00, 0x00], // '='
  62: [0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08], // '>'
  63: [0x0e, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04], // '?'
  64: [0x0e, 0x11, 0x01, 0x0d, 0x15, 0x15, 0x0e], // '@'
  65: [0x0e, 0x11, 0x11, 0x1f, 0x11, 0x11, 0x11], // 'A'
  66: [0x1e, 0x11, 0x11, 0x1e, 0x11, 0x11, 0x1e], // 'B'
  67: [0x0e, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0e], // 'C'
  68: [0x1c, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1c], // 'D'
  69: [0x1f, 0x10, 0x10, 0x1e, 0x10, 0x10, 0x1f], // 'E'
  70: [0x1f, 0x10, 0x10, 0x1e, 0x10, 0x10, 0x10], // 'F'
  71: [0x0e, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0f], // 'G'
  72: [0x11, 0x11, 0x11, 0x1f, 0x11, 0x11, 0x11], // 'H'
  73: [0x0e, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0e], // 'I'
  74: [0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0c], // 'J'
  75: [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11], // 'K'
  76: [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1f], // 'L'
  77: [0x11, 0x1b, 0x15, 0x15, 0x11, 0x11, 0x11], // 'M'
  78: [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11], // 'N'
  79: [0x0e, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0e], // 'O'
  80: [0x1e, 0x11, 0x11, 0x1e, 0x10, 0x10, 0x10], // 'P'
  81: [0x0e, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0d], // 'Q'
  82: [0x1e, 0x11, 0x11, 0x1e, 0x14, 0x12, 0x11], // 'R'
  83: [0x0f, 0x10, 0x10, 0x0e, 0x01, 0x01, 0x1e], // 'S'
  84: [0x1f, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04], // 'T'
  85: [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0e], // 'U'
  86: [0x11, 0x11, 0x11, 0x11, 0x11, 0x0a, 0x04], // 'V'
  87: [0x11, 0x11, 0x11, 0x15, 0x15, 0x1b, 0x11], // 'W'
  88: [0x11, 0x11, 0x0a, 0x04, 0x0a, 0x11, 0x11], // 'X'
  89: [0x11, 0x11, 0x0a, 0x04, 0x04, 0x04, 0x04], // 'Y'
  90: [0x1f, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1f], // 'Z'
  91: [0x0e, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0e], // '['
  92: [0x00, 0x10, 0x08, 0x04, 0x02, 0x01, 0x00], // '\'
  93: [0x0e, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0e], // ']'
  94: [0x04, 0x0a, 0x11, 0x00, 0x00, 0x00, 0x00], // '^'
  95: [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1f], // '_'
  96: [0x08, 0x04, 0x02, 0x00, 0x00, 0x00, 0x00], // '`'
  97: [0x00, 0x00, 0x0e, 0x01, 0x0f, 0x11, 0x0f], // 'a'
  98: [0x10, 0x10, 0x16, 0x19, 0x11, 0x11, 0x1e], // 'b'
  99: [0x00, 0x00, 0x0e, 0x10, 0x10, 0x11, 0x0e], // 'c'
  100: [0x01, 0x01, 0x0d, 0x13, 0x11, 0x11, 0x0f], // 'd'
  101: [0x00, 0x00, 0x0e, 0x11, 0x1f, 0x10, 0x0e], // 'e'
  102: [0x06, 0x09, 0x08, 0x1c, 0x08, 0x08, 0x08], // 'f'
  103: [0x00, 0x0f, 0x11, 0x11, 0x0f, 0x01, 0x0e], // 'g'
  104: [0x10, 0x10, 0x16, 0x19, 0x11, 0x11, 0x11], // 'h'
  105: [0x04, 0x00, 0x0c, 0x04, 0x04, 0x04, 0x0e], // 'i'
  106: [0x02, 0x00, 0x06, 0x02, 0x02, 0x12, 0x0c], // 'j'
  107: [0x10, 0x10, 0x12, 0x14, 0x18, 0x14, 0x12], // 'k'
  108: [0x0c, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0e], // 'l'
  109: [0x00, 0x00, 0x1a, 0x15, 0x15, 0x11, 0x11], // 'm'
  110: [0x00, 0x00, 0x16, 0x19, 0x11, 0x11, 0x11], // 'n'
  111: [0x00, 0x00, 0x0e, 0x11, 0x11, 0x11, 0x0e], // 'o'
  112: [0x00, 0x00, 0x1e, 0x11, 0x1e, 0x10, 0x10], // 'p'
  113: [0x00, 0x00, 0x0d, 0x13, 0x0f, 0x01, 0x01], // 'q'
  114: [0x00, 0x00, 0x16, 0x19, 0x10, 0x10, 0x10], // 'r'
  115: [0x00, 0x00, 0x0e, 0x10, 0x0e, 0x01, 0x1e], // 's'
  116: [0x08, 0x08, 0x1c, 0x08, 0x08, 0x09, 0x06], // 't'
  117: [0x00, 0x00, 0x11, 0x11, 0x11, 0x13, 0x0d], // 'u'
  118: [0x00, 0x00, 0x11, 0x11, 0x11, 0x0a, 0x04], // 'v'
  119: [0x00, 0x00, 0x11, 0x11, 0x15, 0x15, 0x0a], // 'w'
  120: [0x00, 0x00, 0x11, 0x0a, 0x04, 0x0a, 0x11], // 'x'
  121: [0x00, 0x00, 0x11, 0x11, 0x0f, 0x01, 0x0e], // 'y'
  122: [0x00, 0x00, 0x1f, 0x02, 0x04, 0x08, 0x1f], // 'z'
  123: [0x02, 0x04, 0x04, 0x08, 0x04, 0x04, 0x02], // '{'
  124: [0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04], // '|'
  125: [0x08, 0x04, 0x04, 0x02, 0x04, 0x04, 0x08], // '}'
  126: [0x00, 0x00, 0x08, 0x15, 0x02, 0x00, 0x00], // '~'
};

/** Rasterizes a 5x7 ASCII glyph scaled cleanly to `fontSize`. */
function rasterizeAsciiBitmap(codePoint: number, fontSize: number): RasterizedGlyph {
  const rows = ASCII_5X7[codePoint];
  const scale = Math.max(1, Math.round(fontSize / 8));
  const width = 5 * scale;
  const height = 7 * scale;
  const advance = 6 * scale;
  if (!rows || codePoint === 0x20) {
    return {
      width: 0,
      height: 0,
      advance,
      bearingX: 0,
      bearingY: height,
      alpha: new Uint8Array(0),
    };
  }
  const alpha = new Uint8Array(width * height);
  for (let row = 0; row < 7; row++) {
    const mask = rows[row] as number;
    for (let col = 0; col < 5; col++) {
      if ((mask & (1 << (4 - col))) === 0) continue;
      for (let sy = 0; sy < scale; sy++) {
        const py = row * scale + sy;
        for (let sx = 0; sx < scale; sx++) {
          alpha[py * width + (col * scale + sx)] = 255;
        }
      }
    }
  }
  return { width, height, advance, bearingX: 0, bearingY: height, alpha };
}

/**
 * Deterministic fallback glyph rasterizer for non-ASCII / CJK code points in headless environments
 * without Canvas2D: produces a framed 8x8 stroke pattern uniquely seeded by `codePoint`.
 */
function rasterizeDeterministicFallback(codePoint: number, fontSize: number): RasterizedGlyph {
  const size = Math.max(8, Math.round(fontSize));
  const alpha = new Uint8Array(size * size);
  const stroke = Math.max(1, Math.round(size / 8));
  const seed = Math.imul(codePoint ^ 0x9e3779b1, 0x85ebca6b) >>> 0;
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const border = x < stroke || y < stroke || x >= size - stroke || y >= size - stroke;
      const cellX = Math.floor((x * 4) / size);
      const cellY = Math.floor((y * 4) / size);
      const bit = (seed >>> ((cellY * 4 + cellX) & 31)) & 1;
      if (border || bit === 1) alpha[y * size + x] = 255;
    }
  }
  return {
    width: size,
    height: size,
    advance: size + Math.max(1, Math.round(size * 0.1)),
    bearingX: 0,
    bearingY: size,
    alpha,
  };
}

/** Rasterizes a glyph using OffscreenCanvas 2D when available in browsers/workers. */
function tryRasterizeCanvas2d(
  codePoint: number,
  fontSize: number,
  fontFamily: string,
): Optional<RasterizedGlyph> {
  if (typeof OffscreenCanvas === "undefined") return undefined;
  const char = String.fromCodePoint(codePoint);
  const pad = Math.ceil(fontSize * 0.3);
  const dim = Math.max(8, Math.ceil(fontSize + pad * 2));
  const canvas = new OffscreenCanvas(dim, dim);
  const ctx = canvas.getContext("2d");
  if (!ctx) return undefined;
  ctx.font = `${fontSize}px ${fontFamily}`;
  ctx.textBaseline = "top";
  ctx.fillStyle = "#ffffff";
  const metrics = ctx.measureText(char);
  const advance = Math.max(1, Math.ceil(metrics.width));
  if (codePoint === 0x20) {
    return {
      width: 0,
      height: 0,
      advance,
      bearingX: 0,
      bearingY: Math.ceil(fontSize),
      alpha: new Uint8Array(0),
    };
  }
  const cw = Math.min(dim, Math.max(advance + 2, Math.ceil(fontSize * 1.25)));
  const ch = Math.min(dim, Math.ceil(fontSize * 1.25));
  ctx.clearRect(0, 0, cw, ch);
  ctx.fillText(char, 1, 1);
  const img = ctx.getImageData(0, 0, cw, ch);
  const alpha = new Uint8Array(cw * ch);
  for (let i = 0; i < cw * ch; i++) {
    alpha[i] = img.data[i * 4 + 3] as number;
  }
  return {
    width: cw,
    height: ch,
    advance,
    bearingX: 0,
    bearingY: Math.ceil(fontSize),
    alpha,
  };
}

/**
 * Dynamic shelf-packed `r8unorm` glyph atlas shared across UI render passes.
 * Works identically in headless Node (built-in crisp ASCII bitmap + deterministic CJK fallback)
 * and browsers (OffscreenCanvas 2D dynamic rasterization for full Unicode / CJK).
 */
export class GlyphAtlas {
  readonly width: number;
  readonly height: number;
  readonly pixels: Uint8Array;
  readonly #fontFamily: string;
  readonly #rasterizer: Optional<GlyphRasterizer>;
  readonly #entries: Map<string, GlyphEntry> = new Map();
  #cursorX = 1;
  #cursorY = 1;
  #rowHeight = 0;
  #dirty = true;
  #texture: Nullable<GPUTexture> = null;
  #device: Nullable<GPUDevice> = null;

  constructor(options: GlyphAtlasOptions = {}) {
    this.width = options.width ?? 512;
    this.height = options.height ?? 512;
    this.#fontFamily = options.fontFamily ?? "sans-serif";
    this.#rasterizer = options.rasterizer;
    this.pixels = new Uint8Array(this.width * this.height);
  }

  getGlyph(codePoint: number, fontSize: number): GlyphEntry {
    const quantized = Math.max(6, Math.round(fontSize));
    const key = `${codePoint}:${quantized}`;
    const cached = this.#entries.get(key);
    if (cached) return cached;

    const rasterized = this.#rasterize(codePoint, quantized);
    let u0 = 0;
    let v0 = 0;
    let u1 = 0;
    let v1 = 0;

    let packed = rasterized.width === 0 || rasterized.height === 0;
    if (!packed) {
      if (this.#cursorX + rasterized.width + 1 > this.width) {
        this.#cursorX = 1;
        this.#cursorY += this.#rowHeight + 1;
        this.#rowHeight = 0;
      }
      if (
        this.#cursorX + rasterized.width + 1 <= this.width &&
        this.#cursorY + rasterized.height + 1 <= this.height
      ) {
        const ox = this.#cursorX;
        const oy = this.#cursorY;
        for (let row = 0; row < rasterized.height; row++) {
          const srcOffset = row * rasterized.width;
          const dstOffset = (oy + row) * this.width + ox;
          this.pixels.set(
            rasterized.alpha.subarray(srcOffset, srcOffset + rasterized.width),
            dstOffset,
          );
        }
        u0 = ox / this.width;
        v0 = oy / this.height;
        u1 = (ox + rasterized.width) / this.width;
        v1 = (oy + rasterized.height) / this.height;
        this.#cursorX += rasterized.width + 1;
        if (rasterized.height > this.#rowHeight) this.#rowHeight = rasterized.height;
        this.#dirty = true;
        packed = true;
      }
    }

    const entry: GlyphEntry = {
      codePoint,
      fontSize: quantized,
      width: rasterized.width,
      height: rasterized.height,
      advance: rasterized.advance,
      bearingX: rasterized.bearingX,
      bearingY: rasterized.bearingY,
      u0,
      v0,
      u1,
      v1,
    };
    if (packed) {
      this.#entries.set(key, entry);
    }
    return entry;
  }

  measureText(text: string, fontSize: number): readonly [number, number] {
    const quantized = Math.max(6, Math.round(fontSize));
    const lineHeight = Math.ceil(quantized * 1.25);
    if (text.length === 0) return [0, lineHeight];
    const lines = text.split("\n");
    let maxW = 0;
    for (const line of lines) {
      let lineW = 0;
      for (const ch of line) {
        const cp = ch.codePointAt(0);
        if (cp === undefined) continue;
        lineW += this.getGlyph(cp, quantized).advance;
      }
      if (lineW > maxW) maxW = lineW;
    }
    return [maxW, lines.length * lineHeight];
  }

  /** Ensures the GPU `r8unorm` texture exists on `device` and uploads any newly packed glyphs. */
  syncTexture(device: GPUDevice): GPUTexture {
    if (this.#texture === null || this.#device !== device) {
      this.#texture?.destroy();
      this.#texture = device.createTexture({
        label: "icicle.ui.glyphAtlas",
        size: [this.width, this.height],
        format: "r8unorm",
        usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
      });
      this.#device = device;
      this.#dirty = true;
    }
    if (this.#dirty) {
      device.queue.writeTexture(
        { texture: this.#texture },
        this.pixels,
        { bytesPerRow: this.width, rowsPerImage: this.height },
        [this.width, this.height],
      );
      this.#dirty = false;
    }
    return this.#texture;
  }

  destroy(): void {
    this.#texture?.destroy();
    this.#texture = null;
    this.#device = null;
  }

  #rasterize(codePoint: number, fontSize: number): RasterizedGlyph {
    if (this.#rasterizer) return this.#rasterizer(codePoint, fontSize);
    if (codePoint >= 0x20 && codePoint <= 0x7e) {
      return rasterizeAsciiBitmap(codePoint, fontSize);
    }
    const canvasGlyph = tryRasterizeCanvas2d(codePoint, fontSize, this.#fontFamily);
    if (canvasGlyph) return canvasGlyph;
    return rasterizeDeterministicFallback(codePoint, fontSize);
  }
}
