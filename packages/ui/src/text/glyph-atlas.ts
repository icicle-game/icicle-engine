import type { Nullable, Optional } from "@icicle-engine/core";
import type { TextEngine } from "@icicle-engine/text";

/** Where a packed glyph's coverage sits in the atlas, in texels, and where it sits on the pen. */
export interface AtlasGlyph {
  readonly page: number;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  /** From the pen position to the bitmap's left edge, device pixels. */
  readonly left: number;
  /** From the baseline up to the bitmap's top edge, device pixels. */
  readonly top: number;
}

export interface GlyphAtlasOptions {
  /** The side of a page in texels; 1024 by default. */
  readonly pageSize?: Optional<number>;
  /** The most pages the atlas grows to; 8 by default. */
  readonly maxPages?: Optional<number>;
}

interface Entry {
  readonly glyph: AtlasGlyph;
  readonly key: string;
}

interface Page {
  /** The skyline's segments, left to right: each starts at `x` and is filled up to `y`. */
  skyline: { x: number; y: number; width: number }[];
  entries: Entry[];
  lastUsed: number;
}

/** The lowest place a `w` x `h` rectangle fits on the skyline, or undefined when it does not. */
function skylineFit(page: Page, w: number, h: number, size: number): Optional<[number, number]> {
  let best: Optional<[number, number, number]>;
  const { skyline } = page;
  for (let i = 0; i < skyline.length; i++) {
    const x = (skyline[i] as Page["skyline"][number]).x;
    if (x + w > size) break;
    let y = 0;
    for (let j = i, covered = 0; covered < w; j++) {
      const s = skyline[j] as Page["skyline"][number];
      y = Math.max(y, s.y);
      covered = s.x + s.width - x;
    }
    if (y + h <= size && (best === undefined || y < best[1])) best = [x, y, i];
  }
  if (best === undefined) return undefined;
  const [x, y, i] = best;
  // The new segment replaces what it covers; a partly covered segment keeps its right part.
  const segment = { x, y: y + h, width: w };
  let j = i;
  while (j < skyline.length) {
    const s = skyline[j] as Page["skyline"][number];
    if (s.x + s.width <= x + w) {
      j++;
      continue;
    }
    if (s.x < x + w) {
      s.width -= x + w - s.x;
      s.x = x + w;
    }
    break;
  }
  skyline.splice(i, j - i, segment);
  return [x, y];
}

const emptyPage = (size: number): Page => ({
  skyline: [{ x: 0, y: 0, width: size }],
  entries: [],
  lastUsed: -1,
});

/**
 * Glyph coverage from the Text Engine packed into `r8unorm` pages of one texture array: a skyline
 * packer per page, whole-page least-recently-used eviction and per-glyph uploads.
 */
export class GlyphAtlas {
  readonly engine: TextEngine;
  readonly pageSize: number;
  readonly maxPages: number;
  /** How many pages were cleared to make room. */
  evictions = 0;
  /** Changes whenever packed glyphs are dropped, so instances written before are stale. */
  generation = 0;
  readonly #entries = new Map<string, Entry>();
  readonly #pages: Page[] = [];
  #frame = 0;
  #warned = false;
  #pending: { page: number; x: number; y: number; w: number; h: number; data: Uint8Array }[] = [];
  #texture: Nullable<GPUTexture> = null;
  #device: Nullable<GPUDevice> = null;
  /** Textures replaced by a larger array this frame; earlier views of the frame still bind them. */
  #retired: GPUTexture[] = [];

  constructor(engine: TextEngine, options: GlyphAtlasOptions = {}) {
    this.engine = engine;
    this.pageSize = options.pageSize ?? 1024;
    this.maxPages = options.maxPages ?? 8;
  }

  get pages(): number {
    return this.#pages.length;
  }

  /** How many glyphs are packed. */
  get glyphs(): number {
    return this.#entries.size;
  }

  /** Starts a frame: glyphs looked up from now on stay until the next call. */
  nextFrame(): void {
    this.#frame++;
    for (const texture of this.#retired) texture.destroy();
    this.#retired = [];
  }

  /**
   * The glyph at `size26_6` device pixels in subpixel `bin`, rasterized and packed on first use.
   * Undefined when every page holds glyphs of this frame: it is drawn from the next frame on.
   */
  glyph(instance: number, glyph: number, size26_6: number, bin: number): Optional<AtlasGlyph> {
    const key = `${instance}:${glyph}:${size26_6}:${bin}`;
    const hit = this.#entries.get(key);
    if (hit) {
      const page = this.#pages[hit.glyph.page];
      if (page) page.lastUsed = this.#frame;
      return hit.glyph;
    }
    const r = this.engine.rasterize(instance, glyph, size26_6, bin);
    if (r.width === 0 || r.height === 0) {
      const empty = { page: 0, x: 0, y: 0, width: 0, height: 0, left: r.left, top: r.top };
      this.#entries.set(key, { glyph: empty, key });
      return empty;
    }
    // One texel of gap all around, and one more to the right for a shifted outline.
    const w = r.width + 2 + (bin === 0 ? 0 : 1);
    const h = r.height + 2;
    const placed = this.#place(w, h);
    if (placed === undefined) {
      if (!this.#warned) {
        console.warn(
          `The glyph atlas is full of glyphs drawn this frame (${this.maxPages} pages); some text shows from the next frame.`,
        );
        this.#warned = true;
      }
      return undefined;
    }
    const [index, x, y] = placed;
    const entry: Entry = {
      key,
      glyph: {
        page: index,
        x: x + 1,
        y: y + 1,
        width: r.width,
        height: r.height,
        left: r.left,
        top: r.top,
      },
    };
    const page = this.#pages[index] as Page;
    page.entries.push(entry);
    page.lastUsed = this.#frame;
    this.#entries.set(key, entry);
    this.#pending.push({
      page: index,
      x: x + 1,
      y: y + 1,
      w: r.width,
      h: r.height,
      data: r.coverage,
    });
    return entry.glyph;
  }

  #place(w: number, h: number): Optional<[number, number, number]> {
    for (const [i, page] of this.#pages.entries()) {
      const at = skylineFit(page, w, h, this.pageSize);
      if (at) return [i, ...at];
    }
    if (this.#pages.length < this.maxPages) {
      this.#pages.push(emptyPage(this.pageSize));
      const at = skylineFit(this.#pages.at(-1) as Page, w, h, this.pageSize);
      return at ? [this.#pages.length - 1, ...at] : undefined;
    }
    let lru: Optional<number>;
    for (const [i, page] of this.#pages.entries()) {
      if (page.lastUsed === this.#frame) continue;
      if (lru === undefined || page.lastUsed < (this.#pages[lru] as Page).lastUsed) lru = i;
    }
    if (lru === undefined) return undefined;
    const page = this.#pages[lru] as Page;
    for (const entry of page.entries) this.#entries.delete(entry.key);
    this.#pending = this.#pending.filter((p) => p.page !== lru);
    this.#pages[lru] = emptyPage(this.pageSize);
    this.evictions++;
    this.generation++;
    const at = skylineFit(this.#pages[lru] as Page, w, h, this.pageSize);
    return at ? [lru, ...at] : undefined;
  }

  /**
   * The `r8unorm` texture array on `device` with every packed glyph uploaded. A new device (after a
   * device loss) starts the atlas over: its glyphs are rasterized again as text uses them.
   */
  sync(device: GPUDevice): GPUTexture {
    if (this.#device !== device) {
      // shortcut: glyphs packed before the first sync on a new device draw blank for that frame.
      if (this.#device !== null) this.#reset();
      this.#device = device;
    }
    const layers = Math.max(1, this.#pages.length);
    if (this.#texture === null || this.#texture.depthOrArrayLayers < layers) {
      const texture = device.createTexture({
        label: "icicle.ui.glyphAtlas",
        size: [this.pageSize, this.pageSize, layers],
        format: "r8unorm",
        usage:
          GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC,
      });
      if (this.#texture) {
        const encoder = device.createCommandEncoder({ label: "icicle.ui.glyphAtlas.grow" });
        encoder.copyTextureToTexture({ texture: this.#texture }, { texture }, [
          this.pageSize,
          this.pageSize,
          this.#texture.depthOrArrayLayers,
        ]);
        device.queue.submit([encoder.finish()]);
        this.#retired.push(this.#texture);
      }
      this.#texture = texture;
    }
    for (const { page, x, y, w, h, data } of this.#pending) {
      device.queue.writeTexture(
        { texture: this.#texture, origin: [x, y, page] },
        data as Uint8Array<ArrayBuffer>,
        { bytesPerRow: w, rowsPerImage: h },
        [w, h, 1],
      );
    }
    this.#pending = [];
    return this.#texture;
  }

  #reset(): void {
    this.generation++;
    this.#entries.clear();
    this.#pages.length = 0;
    this.#pending = [];
    this.#texture = null;
  }

  /** Frees the texture and forgets every glyph; a later `sync` starts over. */
  destroy(): void {
    this.#texture?.destroy();
    for (const texture of this.#retired) texture.destroy();
    this.#retired = [];
    this.#reset();
    this.#device = null;
  }
}
