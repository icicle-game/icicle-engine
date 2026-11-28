import type {
  HostFontFamily,
  HostFontWeight,
  HostGlyphRasterizer,
  HostRasterizedGlyph,
  Nullable,
  Optional,
} from "@icicle-engine/core";

/** Rasterized single-channel alpha bitmap and baseline metrics for one glyph at a pixel size. */
export type RasterizedGlyph = HostRasterizedGlyph;

/** Custom glyph rasterizer callback (e.g., native FreeType on desktop or Canvas2D override). */
export type GlyphRasterizer = HostGlyphRasterizer;

/** Packed glyph metrics and normalized UV coordinates inside a `GlyphAtlas`. */
export interface GlyphEntry {
  readonly codePoint: number;
  readonly fontSize: number;
  readonly family: HostFontFamily;
  readonly weight: HostFontWeight;
  readonly width: number;
  readonly height: number;
  readonly advance: number;
  readonly bearingX: number;
  readonly bearingY: number;
  readonly ascent: number;
  readonly descent: number;
  readonly u0: number;
  readonly v0: number;
  readonly u1: number;
  readonly v1: number;
}

export interface GlyphAtlasOptions {
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly fontFamily?: Optional<string>;
  readonly monoFontFamily?: Optional<string>;
  readonly rasterizer?: Optional<GlyphRasterizer>;
}

/**
 * Compact 5x7 monochrome bitmap font used strictly as a last-resort deterministic fallback in
 * pure headless unit tests without a native FreeType rasterizer or browser Canvas2D.
 */
const ASCII_5X7: Readonly<Record<number, readonly number[]>> = {
  32: [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
  33: [0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04],
  34: [0x0a, 0x0a, 0x0a, 0x00, 0x00, 0x00, 0x00],
  35: [0x0a, 0x0a, 0x1f, 0x0a, 0x1f, 0x0a, 0x0a],
  36: [0x04, 0x0f, 0x14, 0x0e, 0x05, 0x1e, 0x04],
  37: [0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03],
  38: [0x0c, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0d],
  39: [0x06, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00],
  40: [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
  41: [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
  42: [0x00, 0x04, 0x15, 0x0e, 0x15, 0x04, 0x00],
  43: [0x00, 0x04, 0x04, 0x1f, 0x04, 0x04, 0x00],
  44: [0x00, 0x00, 0x00, 0x00, 0x06, 0x04, 0x08],
  45: [0x00, 0x00, 0x00, 0x1f, 0x00, 0x00, 0x00],
  46: [0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x06],
  47: [0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x00],
  48: [0x0e, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0e],
  49: [0x04, 0x0c, 0x04, 0x04, 0x04, 0x04, 0x0e],
  50: [0x0e, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1f],
  51: [0x1f, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0e],
  52: [0x02, 0x06, 0x0a, 0x12, 0x1f, 0x02, 0x02],
  53: [0x1f, 0x10, 0x1e, 0x01, 0x01, 0x11, 0x0e],
  54: [0x06, 0x08, 0x10, 0x1e, 0x11, 0x11, 0x0e],
  55: [0x1f, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
  56: [0x0e, 0x11, 0x11, 0x0e, 0x11, 0x11, 0x0e],
  57: [0x0e, 0x11, 0x11, 0x0f, 0x01, 0x02, 0x0c],
  58: [0x00, 0x06, 0x06, 0x00, 0x06, 0x06, 0x00],
  59: [0x00, 0x06, 0x06, 0x00, 0x06, 0x04, 0x08],
  60: [0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02],
  61: [0x00, 0x00, 0x1f, 0x00, 0x1f, 0x00, 0x00],
  62: [0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08],
  63: [0x0e, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04],
  64: [0x0e, 0x11, 0x01, 0x0d, 0x15, 0x15, 0x0e],
  65: [0x0e, 0x11, 0x11, 0x1f, 0x11, 0x11, 0x11],
  66: [0x1e, 0x11, 0x11, 0x1e, 0x11, 0x11, 0x1e],
  67: [0x0e, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0e],
  68: [0x1c, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1c],
  69: [0x1f, 0x10, 0x10, 0x1e, 0x10, 0x10, 0x1f],
  70: [0x1f, 0x10, 0x10, 0x1e, 0x10, 0x10, 0x10],
  71: [0x0e, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0f],
  72: [0x11, 0x11, 0x11, 0x1f, 0x11, 0x11, 0x11],
  73: [0x0e, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0e],
  74: [0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0c],
  75: [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
  76: [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1f],
  77: [0x11, 0x1b, 0x15, 0x15, 0x11, 0x11, 0x11],
  78: [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
  79: [0x0e, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0e],
  80: [0x1e, 0x11, 0x11, 0x1e, 0x10, 0x10, 0x10],
  81: [0x0e, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0d],
  82: [0x1e, 0x11, 0x11, 0x1e, 0x14, 0x12, 0x11],
  83: [0x0f, 0x10, 0x10, 0x0e, 0x01, 0x01, 0x1e],
  84: [0x1f, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
  85: [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0e],
  86: [0x11, 0x11, 0x11, 0x11, 0x11, 0x0a, 0x04],
  87: [0x11, 0x11, 0x11, 0x15, 0x15, 0x1b, 0x11],
  88: [0x11, 0x11, 0x0a, 0x04, 0x0a, 0x11, 0x11],
  89: [0x11, 0x11, 0x0a, 0x04, 0x04, 0x04, 0x04],
  90: [0x1f, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1f],
  91: [0x0e, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0e],
  92: [0x00, 0x10, 0x08, 0x04, 0x02, 0x01, 0x00],
  93: [0x0e, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0e],
  94: [0x04, 0x0a, 0x11, 0x00, 0x00, 0x00, 0x00],
  95: [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1f],
  96: [0x08, 0x04, 0x02, 0x00, 0x00, 0x00, 0x00],
  97: [0x00, 0x00, 0x0e, 0x01, 0x0f, 0x11, 0x0f],
  98: [0x10, 0x10, 0x16, 0x19, 0x11, 0x11, 0x1e],
  99: [0x00, 0x00, 0x0e, 0x10, 0x10, 0x11, 0x0e],
  100: [0x01, 0x01, 0x0d, 0x13, 0x11, 0x11, 0x0f],
  101: [0x00, 0x00, 0x0e, 0x11, 0x1f, 0x10, 0x0e],
  102: [0x06, 0x09, 0x08, 0x1c, 0x08, 0x08, 0x08],
  103: [0x00, 0x0f, 0x11, 0x11, 0x0f, 0x01, 0x0e],
  104: [0x10, 0x10, 0x16, 0x19, 0x11, 0x11, 0x11],
  105: [0x04, 0x00, 0x0c, 0x04, 0x04, 0x04, 0x0e],
  106: [0x02, 0x00, 0x06, 0x02, 0x02, 0x12, 0x0c],
  107: [0x10, 0x10, 0x12, 0x14, 0x18, 0x14, 0x12],
  108: [0x0c, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0e],
  109: [0x00, 0x00, 0x1a, 0x15, 0x15, 0x11, 0x11],
  110: [0x00, 0x00, 0x16, 0x19, 0x11, 0x11, 0x11],
  111: [0x00, 0x00, 0x0e, 0x11, 0x11, 0x11, 0x0e],
  112: [0x00, 0x00, 0x1e, 0x11, 0x1e, 0x10, 0x10],
  113: [0x00, 0x00, 0x0d, 0x13, 0x0f, 0x01, 0x01],
  114: [0x00, 0x00, 0x16, 0x19, 0x10, 0x10, 0x10],
  115: [0x00, 0x00, 0x0e, 0x10, 0x0e, 0x01, 0x1e],
  116: [0x08, 0x08, 0x1c, 0x08, 0x08, 0x09, 0x06],
  117: [0x00, 0x00, 0x11, 0x11, 0x11, 0x13, 0x0d],
  118: [0x00, 0x00, 0x11, 0x11, 0x11, 0x0a, 0x04],
  119: [0x00, 0x00, 0x11, 0x11, 0x15, 0x15, 0x0a],
  120: [0x00, 0x00, 0x11, 0x0a, 0x04, 0x0a, 0x11],
  121: [0x00, 0x00, 0x11, 0x11, 0x0f, 0x01, 0x0e],
  122: [0x00, 0x00, 0x1f, 0x02, 0x04, 0x08, 0x1f],
  123: [0x02, 0x04, 0x04, 0x08, 0x04, 0x04, 0x02],
  124: [0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
  125: [0x08, 0x04, 0x04, 0x02, 0x04, 0x04, 0x08],
  126: [0x00, 0x00, 0x08, 0x15, 0x02, 0x00, 0x00],
};

function rasterizeAsciiFallback(codePoint: number, fontSize: number): RasterizedGlyph {
  const rows = ASCII_5X7[codePoint];
  const scale = Math.max(1, Math.round(fontSize / 10));
  const width = 5 * scale;
  const height = 7 * scale;
  const advance = 6 * scale;
  const ascent = height;
  if (!rows || codePoint === 0x20) {
    return {
      width: 0,
      height: 0,
      advance,
      bearingX: 0,
      bearingY: ascent,
      ascent,
      descent: Math.max(1, Math.round(fontSize * 0.2)),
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
  return {
    width,
    height,
    advance,
    bearingX: 0,
    bearingY: ascent,
    ascent,
    descent: Math.max(1, Math.round(fontSize * 0.2)),
    alpha,
  };
}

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
  const ascent = Math.round(size * 0.85);
  return {
    width: size,
    height: size,
    advance: size + Math.max(1, Math.round(size * 0.1)),
    bearingX: 0,
    bearingY: ascent,
    ascent,
    descent: Math.max(1, size - ascent),
    alpha,
  };
}

/** Rasterizes both Latin and CJK glyphs with crisp OS-hinted fonts via browser OffscreenCanvas 2D. */
function tryRasterizeCanvas2d(
  codePoint: number,
  fontSize: number,
  family: HostFontFamily,
  weight: HostFontWeight,
  sansFontFamily: string,
  monoFontFamily: string,
): Optional<RasterizedGlyph> {
  if (typeof OffscreenCanvas === "undefined") return undefined;
  const char = String.fromCodePoint(codePoint);
  const pad = Math.max(4, Math.ceil(fontSize * 0.35));
  const dim = Math.max(16, Math.ceil(fontSize * 1.6 + pad * 2));
  const canvas = new OffscreenCanvas(dim, dim);
  const ctx = canvas.getContext("2d");
  if (!ctx) return undefined;
  const cssWeight = weight === "bold" ? "700" : weight === "semibold" ? "600" : "400";
  const cssFamily = family === "mono" ? monoFontFamily : sansFontFamily;
  ctx.font = `${cssWeight} ${fontSize}px ${cssFamily}`;
  ctx.textBaseline = "alphabetic";
  ctx.fillStyle = "#ffffff";
  const metrics = ctx.measureText(char);
  const advance = Math.max(1, Math.round(metrics.width));
  const ascent = Math.max(
    1,
    Math.ceil(metrics.fontBoundingBoxAscent || metrics.actualBoundingBoxAscent || fontSize * 0.82),
  );
  const descent = Math.max(
    1,
    Math.ceil(
      metrics.fontBoundingBoxDescent || metrics.actualBoundingBoxDescent || fontSize * 0.22,
    ),
  );
  if (codePoint === 0x20) {
    return {
      width: 0,
      height: 0,
      advance,
      bearingX: 0,
      bearingY: ascent,
      ascent,
      descent,
      alpha: new Uint8Array(0),
    };
  }
  const baselineY = pad + ascent;
  const originX = pad;
  ctx.clearRect(0, 0, dim, dim);
  ctx.fillText(char, originX, baselineY);
  const img = ctx.getImageData(0, 0, dim, dim);

  // Tightly crop non-zero alpha bounds so packed atlas cells stay crisp and compact.
  let minX = dim;
  let minY = dim;
  let maxX = -1;
  let maxY = -1;
  for (let y = 0; y < dim; y++) {
    for (let x = 0; x < dim; x++) {
      if ((img.data[(y * dim + x) * 4 + 3] as number) > 0) {
        if (x < minX) minX = x;
        if (y < minY) minY = y;
        if (x > maxX) maxX = x;
        if (y > maxY) maxY = y;
      }
    }
  }
  if (maxX < minX || maxY < minY) {
    return {
      width: 0,
      height: 0,
      advance,
      bearingX: 0,
      bearingY: ascent,
      ascent,
      descent,
      alpha: new Uint8Array(0),
    };
  }
  const cw = maxX - minX + 1;
  const ch = maxY - minY + 1;
  const alpha = new Uint8Array(cw * ch);
  for (let y = 0; y < ch; y++) {
    for (let x = 0; x < cw; x++) {
      alpha[y * cw + x] = img.data[((minY + y) * dim + (minX + x)) * 4 + 3] as number;
    }
  }
  return {
    width: cw,
    height: ch,
    advance,
    bearingX: minX - originX,
    bearingY: baselineY - minY,
    ascent,
    descent,
    alpha,
  };
}

/**
 * Dynamic shelf-packed `r8unorm` glyph atlas shared across UI render passes.
 * Uses native FreeType TrueType/OpenType rasterization on desktop Hosts, OS-hinted OffscreenCanvas
 * fonts in browsers, and deterministic fallback glyphs only in pure headless unit environments.
 */
export class GlyphAtlas {
  readonly width: number;
  readonly height: number;
  readonly pixels: Uint8Array;
  readonly #sansFontFamily: string;
  readonly #monoFontFamily: string;
  readonly #rasterizer: Optional<GlyphRasterizer>;
  readonly #entries: Map<string, GlyphEntry> = new Map();
  #cursorX = 2;
  #cursorY = 2;
  #rowHeight = 0;
  #dirty = true;
  #texture: Nullable<GPUTexture> = null;
  #device: Nullable<GPUDevice> = null;

  constructor(options: GlyphAtlasOptions = {}) {
    this.width = options.width ?? 2048;
    this.height = options.height ?? 2048;
    this.#sansFontFamily =
      options.fontFamily ??
      'Inter, "Noto Sans SC", "Noto Sans", system-ui, -apple-system, sans-serif';
    this.#monoFontFamily =
      options.monoFontFamily ?? '"JetBrains Mono", "DejaVu Sans Mono", ui-monospace, monospace';
    this.#rasterizer = options.rasterizer;
    this.pixels = new Uint8Array(this.width * this.height);
  }

  getGlyph(
    codePoint: number,
    fontSize: number,
    family: HostFontFamily = "sans",
    weight: HostFontWeight = "normal",
  ): GlyphEntry {
    const quantized = Math.max(6, Math.round(fontSize));
    const key = `${family}:${weight}:${codePoint}:${quantized}`;
    const cached = this.#entries.get(key);
    if (cached) return cached;

    const rasterized = this.#rasterize(codePoint, quantized, family, weight);
    let u0 = 0;
    let v0 = 0;
    let u1 = 0;
    let v1 = 0;

    const pad = 2;
    let packed = rasterized.width === 0 || rasterized.height === 0;
    if (!packed) {
      if (this.#cursorX + rasterized.width + pad > this.width) {
        this.#cursorX = pad;
        this.#cursorY += this.#rowHeight + pad;
        this.#rowHeight = 0;
      }
      if (
        this.#cursorX + rasterized.width + pad <= this.width &&
        this.#cursorY + rasterized.height + pad <= this.height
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
        this.#cursorX += rasterized.width + pad;
        if (rasterized.height > this.#rowHeight) this.#rowHeight = rasterized.height;
        this.#dirty = true;
        packed = true;
      }
    }

    const ascent = rasterized.ascent ?? Math.max(1, Math.round(quantized * 0.82));
    const descent = rasterized.descent ?? Math.max(1, Math.round(quantized * 0.22));
    const entry: GlyphEntry = {
      codePoint,
      fontSize: quantized,
      family,
      weight,
      width: rasterized.width,
      height: rasterized.height,
      advance: rasterized.advance,
      bearingX: rasterized.bearingX,
      bearingY: rasterized.bearingY,
      ascent,
      descent,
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

  measureText(
    text: string,
    fontSize: number,
    family: HostFontFamily = "sans",
    weight: HostFontWeight = "normal",
    scale = 1,
  ): readonly [number, number] {
    const s = Math.max(0.5, Math.min(2.5, scale));
    const quantized = Math.max(6, Math.round(fontSize * s));
    const lineHeight = Math.ceil(fontSize * 1.35);
    if (text.length === 0) return [0, lineHeight];
    const lines = text.split("\n");
    let maxW = 0;
    for (const line of lines) {
      let lineW = 0;
      for (const ch of line) {
        const cp = ch.codePointAt(0);
        if (cp === undefined) continue;
        lineW += this.getGlyph(cp, quantized, family, weight).advance;
      }
      if (lineW > maxW) maxW = lineW;
    }
    return [maxW / s, lines.length * lineHeight];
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

  #rasterize(
    codePoint: number,
    fontSize: number,
    family: HostFontFamily,
    weight: HostFontWeight,
  ): RasterizedGlyph {
    if (this.#rasterizer) {
      const native = this.#rasterizer(codePoint, fontSize, family, weight);
      if (native) return native;
    }
    const canvasGlyph = tryRasterizeCanvas2d(
      codePoint,
      fontSize,
      family,
      weight,
      this.#sansFontFamily,
      this.#monoFontFamily,
    );
    if (canvasGlyph) return canvasGlyph;
    if (codePoint >= 0x20 && codePoint <= 0x7e) {
      return rasterizeAsciiFallback(codePoint, fontSize);
    }
    return rasterizeDeterministicFallback(codePoint, fontSize);
  }
}
