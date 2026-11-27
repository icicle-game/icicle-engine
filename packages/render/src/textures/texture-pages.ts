import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import type { BakedTexture, TextureUsage } from "./baked-texture.ts";
import { samplerKinds, type TextureTableEntry, type UvRect } from "./texture-table.ts";

/** A Texture Page Group: a `texture_2d_array` of square pages sharing one format. */
export interface TexturePageGroup {
  readonly format: "rgba8unorm-srgb" | "rgba8unorm";
  /** Edge length of every page, in pixels: a Size Tier for `wrap`. */
  readonly size: number;
  /** The layers it starts with once it holds a Texture; it doubles them whenever it is full. */
  readonly layers: number;
  /** `wrap`, the default, gives each Texture a whole page with every mip; `atlas` packs Textures into pages without mips. */
  readonly usage?: TextureUsage;
}

/** The four Size Tiers in sRGB and linear for `wrap` Textures, then a 2048 sRGB atlas. */
export const defaultTexturePageGroups: readonly TexturePageGroup[] = [
  ...[256, 512, 1024, 2048].flatMap((size) =>
    (["rgba8unorm-srgb", "rgba8unorm"] as const).map((format) => ({ format, size, layers: 1 })),
  ),
  { format: "rgba8unorm-srgb", size: 2048, layers: 1, usage: "atlas" },
];

/** A Texture Page Group's key in Residency Budgets: `<usage>/<format>/<size>`, like `wrap/rgba8unorm-srgb/2048`. */
export const texturePageGroupKey = ({ usage = "wrap", format, size }: TexturePageGroup): string =>
  `${usage}/${format}/${size}`;

/** The bytes one layer of a group takes on the GPU: its page, and for `wrap` every mip level below it. */
export function layerBytes({ usage = "wrap", size }: TexturePageGroup): number {
  if (usage === "atlas") return 4 * size * size;
  let bytes = 0;
  for (let s = size; s >= 1; s >>= 1) bytes += 4 * s * s;
  return bytes;
}

export interface TexturePagesOptions {
  /** The asset Texture Page Groups, by Texture Table group index; `defaultTexturePageGroups` when left out. */
  readonly groups?: readonly TexturePageGroup[];
  /** The group images are copied into, which grows to fit them; its Texture Table group index follows the asset groups. */
  readonly renderTargets: TexturePageGroup;
  /** The `@group` the sampling library binds the Texture Table, samplers and pages at. */
  readonly bindGroup: number;
}

interface Shelf {
  readonly layer: number;
  readonly y: number;
  readonly height: number;
  x: number;
}

/** An asset group's pages and what is free in them. */
interface Pages {
  readonly config: TexturePageGroup;
  texture?: GPUTexture;
  capacity: number;
  /** `wrap`: freed layers, and the first layer never used. */
  readonly free: number[];
  used: number;
  /** `atlas`: each layer's shelves, and where the next shelf starts in each layer. */
  readonly shelves: Shelf[];
  readonly tops: number[];
  readonly holes: AtlasRegion[];
  /** `atlas`: the entries of the images in its pages, in the order they were added. */
  readonly images: TextureTableEntry[];
}

/** A region of an atlas page, in pixels. */
export interface AtlasRegion {
  readonly layer: number;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

/** How much of an asset group's GPU storage is in use, made, and allowed. */
export interface TexturePageGroupStats {
  /** Its `texturePageGroupKey`. */
  readonly key: string;
  /** `used`: pages a `wrap` Texture holds, or `atlas` pages with any image; `capacity`: pages made. */
  readonly layers: { readonly used: number; readonly capacity: number };
  /** The layers' bytes, and the Residency Budget when it has one. */
  readonly bytes: {
    readonly used: number;
    readonly capacity: number;
    readonly budget?: Optional<number>;
  };
  /** `atlas`: how many pixels of its pages removed images left as holes. */
  readonly holeArea?: Optional<number>;
}

const firstPageBinding = 1 + samplerKinds.length;
const fragmentStage = 2;
const computeStage = 4;
const pageVisibility = fragmentStage | computeStage;

/** One white or magenta pixel, packed into an atlas; with no source size, a zero-sized Sprite of it stays invisible. */
const solid = (color: readonly number[]): BakedTexture => ({
  colorSpace: "srgb",
  usage: "atlas",
  sampler: "nearest-clamp",
  sourceSize: [0, 0],
  pixelsPerUnit: 1,
  anchor: [0.5, 0.5],
  width: 1,
  height: 1,
  levels: [new Uint8Array(color)],
});

/**
 * The Texture Page Groups on the GPU and the shader library that samples them through the Texture
 * Table. `add` places a Texture's pixels; a full group grows into twice the layers, moving its
 * pages, so Texture Table entries stay valid. The images Views render to have a group of their
 * own, which `placeImages` sizes to fit them.
 */
export class TexturePages {
  /** Texture Table group index of the render-target group. */
  readonly renderTargetGroup: number;
  /** Bind group layout matching `library`: the Texture Table buffer, samplers, and all page groups. */
  readonly layout: GPUBindGroupLayout;
  /**
   * `icicle_texture::sample(handle, uv, ddx, ddy) -> vec4f` samples a Texture Handle's region with
   * explicit gradients; handle 0 samples as white.
   */
  readonly library: ShaderLibrary;
  readonly #session: GpuSession;
  readonly #samplers: GPUSampler[];
  readonly #pages: Pages[];
  #renderTargets: GPUTexture;
  // Stands in for a group with no Texture yet, and for the render-target group in a pass that renders into it.
  readonly #emptyPage: GPUTexture;
  #white: Optional<TextureTableEntry>;
  #magenta: Optional<TextureTableEntry>;
  #pagesVersion = 0;
  #bindGroupsVersion = -1;
  #bindGroups = new WeakMap<GPUBuffer, [Optional<GPUBindGroup>, Optional<GPUBindGroup>]>();
  /**
   * The Residency Budget in bytes of each group, by its `texturePageGroupKey`: a group never grows
   * past it, and one that would throws from `add`. The white and magenta placeholders fit regardless.
   */
  budgets: Readonly<Record<string, number>> = {};
  /**
   * Called when an `atlas` group that would grow first repacks its images, the white and magenta
   * placeholders included, into fresh pages: `moves` maps each image's entry to where it now lives,
   * for whoever placed it, like a Texture Table, to point there instead.
   */
  onRepack: Optional<(moves: ReadonlyMap<TextureTableEntry, TextureTableEntry>) => void>;

  constructor(
    session: GpuSession,
    { groups = defaultTexturePageGroups, renderTargets, bindGroup }: TexturePagesOptions,
  ) {
    this.#session = session;
    const page = (label: string, group: TexturePageGroup, usage: number): GPUTexture =>
      session.createTexture({
        label: `icicle.texturePages.${label}`,
        format: group.format,
        size: [group.size, group.size, group.layers],
        usage: GPUTextureUsage.TEXTURE_BINDING | usage,
      });
    this.#pages = groups.map((config) => ({
      config,
      capacity: 0,
      free: [],
      used: 0,
      shelves: [],
      tops: [],
      holes: [],
      images: [],
    }));
    this.#renderTargets = page(
      "renderTargets",
      renderTargets,
      GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_DST,
    );
    this.#emptyPage = page("empty", { ...renderTargets, size: 1, layers: 1 }, 0);
    this.renderTargetGroup = groups.length;
    this.#samplers = samplerKinds.map((kind) => {
      const [filter, address] = kind.split("-") as ["linear" | "nearest", string];
      const addressMode = address === "repeat" ? "repeat" : "clamp-to-edge";
      return session.device.createSampler({
        label: `icicle.${kind}`,
        magFilter: filter,
        minFilter: filter,
        mipmapFilter: filter,
        addressModeU: addressMode,
        addressModeV: addressMode,
      });
    });
    this.layout = session.device.createBindGroupLayout({
      label: "icicle.texturePages",
      entries: [
        { binding: 0, visibility: pageVisibility, buffer: { type: "read-only-storage" } },
        ...samplerKinds.map((_, i) => ({
          binding: 1 + i,
          visibility: pageVisibility,
          sampler: { type: "filtering" as const },
        })),
        ...Array.from({ length: groups.length + 1 }, (_, i) => ({
          binding: firstPageBinding + i,
          visibility: pageVisibility,
          texture: { sampleType: "float" as const, viewDimension: "2d-array" as const },
        })),
      ],
    });
    this.library = sampleLibrary(groups.length + 1, bindGroup);
  }

  /** The page groups' textures by Texture Table group index; `bindGroup` rebuilds automatically after growth or repack. */
  get groups(): readonly GPUTexture[] {
    return [...this.#pages.map((p) => p.texture ?? this.#emptyPage), this.#renderTargets];
  }

  /** Where a white pixel lives: what a Texture samples as before it loads. */
  get white(): TextureTableEntry {
    this.#white ??= this.#add(solid([255, 255, 255, 255]), false);
    return this.#white;
  }

  /** Where a magenta pixel lives: what a Texture samples as when it fails to load. */
  get magenta(): TextureTableEntry {
    this.#magenta ??= this.#add(solid([255, 0, 255, 255]), false);
    return this.#magenta;
  }

  /**
   * Writes a Texture's pixels into the first group of its usage and color space that takes it: a
   * free page of its Size Tier for `wrap`, a shelf of an atlas page with its edge pixels repeated
   * around it for `atlas`. Throws a RangeError when no group takes it, or its group is full and
   * cannot grow within the device's limits and its Residency Budget.
   */
  add(texture: BakedTexture): TextureTableEntry {
    return this.#add(texture, true);
  }

  /** `add`, where the white and magenta placeholders are not `budgeted`, so they always fit. */
  #add(texture: BakedTexture, budgeted: boolean): TextureTableEntry {
    const format = texture.colorSpace === "srgb" ? "rgba8unorm-srgb" : "rgba8unorm";
    const wrap = texture.usage === "wrap";
    const index = this.#pages.findIndex(
      ({ config }) =>
        (config.usage ?? "wrap") === texture.usage &&
        config.format === format &&
        (!wrap || (config.size === texture.width && config.size === texture.height)),
    );
    if (index < 0) {
      const size = wrap ? ` of ${texture.width}×${texture.height}` : "";
      throw new RangeError(
        `No Texture Page Group holds ${texture.usage} ${format} Textures${size}.`,
      );
    }
    const entry = wrap ? this.#addWhole(index, texture) : this.#addPacked(index, texture, budgeted);
    const [width, height] = texture.sourceSize;
    const size = [width / texture.pixelsPerUnit, height / texture.pixelsPerUnit] as const;
    const placed = { ...entry, size };
    if (!wrap) this.#pages[index]?.images.push(placed);
    return placed;
  }

  /**
   * Gives each image of `sizes`, width by height, the render-target page at its position, its pixels
   * from the page's top-left corner, and returns their Texture Table entries. The group grows into
   * pages and layers that fit them all, never shrinking, so the caller copies each image in again.
   */
  placeImages(sizes: readonly (readonly [number, number])[]): TextureTableEntry[] {
    const old = this.#renderTargets;
    const max = this.#session.device.limits.maxTextureDimension2D;
    let size = old.width;
    while (size < Math.max(...sizes.flat())) size *= 2;
    size = Math.min(size, max);
    let layers = old.depthOrArrayLayers;
    while (layers < sizes.length) layers *= 2;
    if (size !== old.width || layers !== old.depthOrArrayLayers) {
      this.#renderTargets = this.#session.createTexture({
        label: "icicle.texturePages.renderTargets",
        format: old.format,
        size: [size, size, layers],
        usage: old.usage,
      });
      old.destroy();
      this.#pagesVersion++;
    }
    return sizes.map(([width, height], layer) => ({
      group: this.renderTargetGroup,
      layer,
      sampler: "linear-clamp",
      // From the first pixel's center to the last's, so linear filtering stays inside the image.
      rect: {
        x: 0.5 / size,
        y: 0.5 / size,
        width: (width - 1) / size,
        height: (height - 1) / size,
      },
    }));
  }

  /** Frees a `wrap` Texture's page for reuse; an `atlas` image's region becomes a hole of its page. */
  remove(entry: TextureTableEntry): void {
    const { group, layer, rect } = entry;
    const pages = this.#pages[group];
    if (!pages) return;
    if ((pages.config.usage ?? "wrap") === "wrap") {
      pages.free.push(layer);
      return;
    }
    // The group repacks its images, and drops its holes, when an image finds no room.
    const { x, y } = rect as UvRect;
    const at = pages.images.findIndex(
      (e) => e.layer === layer && e.rect?.x === x && e.rect?.y === y,
    );
    if (at >= 0) pages.images.splice(at, 1);
    pages.holes.push(region(pages.config.size, entry));
  }

  /** The regions of an `atlas` group's pages that removed images left since it last repacked, in pixels with their borders. */
  holes(group: number): readonly AtlasRegion[] {
    return this.#pages[group]?.holes ?? [];
  }

  /** Each asset group's use of the GPU, by Texture Table group index. */
  stats(): readonly TexturePageGroupStats[] {
    return this.#pages.map(({ config, capacity, free, used, tops, holes }) => {
      const key = texturePageGroupKey(config);
      const wrap = (config.usage ?? "wrap") === "wrap";
      const layers = { used: wrap ? used - free.length : tops.length, capacity };
      const per = layerBytes(config);
      const budget = this.budgets[key];
      const bytes = { used: layers.used * per, capacity: capacity * per };
      const stats = { key, layers, bytes: budget === undefined ? bytes : { ...bytes, budget } };
      if (wrap) return stats;
      return { ...stats, holeArea: holes.reduce((area, h) => area + h.width * h.height, 0) };
    });
  }

  /**
   * Binds the Texture Table buffer, the samplers and every page group for `library` using `layout`,
   * reusing the bind group until `table`, `sampleRenderTargets`, or any backing page texture
   * changes. A pass that renders into a render-target page passes `sampleRenderTargets: false`,
   * because a pass cannot sample a texture it renders into; render-target handles then sample as
   * transparent black.
   */
  bindGroup(
    table: GPUBuffer,
    { sampleRenderTargets = true }: { readonly sampleRenderTargets?: boolean } = {},
  ): GPUBindGroup {
    if (this.#bindGroupsVersion !== this.#pagesVersion) {
      this.#bindGroups = new WeakMap();
      this.#bindGroupsVersion = this.#pagesVersion;
    }
    let pair = this.#bindGroups.get(table);
    if (!pair) {
      pair = [undefined, undefined];
      this.#bindGroups.set(table, pair);
    }
    const slot = sampleRenderTargets ? 1 : 0;
    const cached = pair[slot];
    if (cached) return cached;
    const groups = this.groups.slice(0, this.renderTargetGroup);
    groups.push(sampleRenderTargets ? this.#renderTargets : this.#emptyPage);
    const group = this.#session.device.createBindGroup({
      label: "icicle.texturePages",
      layout: this.layout,
      entries: [
        { binding: 0, resource: { buffer: table } },
        ...this.#samplers.map((resource, i) => ({ binding: 1 + i, resource })),
        ...groups.map((page, i) => ({
          binding: firstPageBinding + i,
          resource: page.createView({ dimension: "2d-array" }),
        })),
      ],
    });
    pair[slot] = group;
    return group;
  }

  #addWhole(group: number, texture: BakedTexture): TextureTableEntry {
    const pages = this.#pages[group] as Pages;
    const layer = pages.free.at(-1) ?? pages.used;
    const page = this.#reserve(group, layer + 1, true);
    if (pages.free.pop() === undefined) pages.used++;
    texture.levels.forEach((level, mipLevel) => {
      const size = Math.max(1, texture.width >> mipLevel);
      this.#session.device.queue.writeTexture(
        { texture: page, mipLevel, origin: [0, 0, layer] },
        level,
        { bytesPerRow: 4 * size },
        [size, size],
      );
    });
    return { group, layer, sampler: texture.sampler };
  }

  #addPacked(group: number, texture: BakedTexture, budgeted: boolean): TextureTableEntry {
    const pages = this.#pages[group] as Pages;
    const { size } = pages.config;
    // Linear filtering reads one pixel further than nearest.
    const border = texture.sampler.startsWith("nearest") ? 1 : 2;
    const [width, height] = [texture.width + 2 * border, texture.height + 2 * border];
    if (width > size || height > size) {
      throw new RangeError(
        `A ${texture.width}×${texture.height} image with its ${border}-pixel border does not fit a ${size}×${size} atlas page.`,
      );
    }
    const fits = () => shelve(pages.shelves, pages.tops, size, pages.capacity, width, height);
    let spot = fits();
    // Repacking reclaims the holes before the group grows.
    if (!spot && pages.holes.length > 0 && this.#repack(group)) spot = fits();
    if (!spot) {
      this.#reserve(group, pages.tops.length + 1, budgeted);
      spot = fits() as Spot;
    }
    const { layer, x, y } = spot;

    const source = texture.levels[0] as Uint8Array;
    const clamp = (v: number, n: number) => Math.min(Math.max(v, 0), n - 1);
    const pixels = new Uint8Array(4 * width * height);
    for (let py = 0; py < height; py++) {
      const sy = clamp(py - border, texture.height);
      for (let px = 0; px < width; px++) {
        const at = 4 * (sy * texture.width + clamp(px - border, texture.width));
        pixels.set(source.subarray(at, at + 4), 4 * (py * width + px));
      }
    }
    this.#session.device.queue.writeTexture(
      { texture: pages.texture as GPUTexture, origin: [x, y, layer] },
      pixels,
      { bytesPerRow: 4 * width },
      [width, height],
    );
    return {
      group,
      layer,
      sampler: texture.sampler,
      rect: {
        x: (x + border) / size,
        y: (y + border) / size,
        width: texture.width / size,
        height: texture.height / size,
      },
    };
  }

  /**
   * The group's texture with room for `layers`, made or grown into twice the layers as needed, or
   * as many as its Residency Budget holds when that is fewer but enough.
   */
  #reserve(group: number, layers: number, budgeted: boolean): GPUTexture {
    const pages = this.#pages[group] as Pages;
    if (pages.texture && pages.capacity >= layers) return pages.texture;
    const { device } = this.#session;
    const max = device.limits.maxTextureArrayLayers;
    if (layers > max) {
      throw new RangeError(
        `Texture Page Group ${group} is full: it has ${max} layers, the most the device allows.`,
      );
    }
    const { config } = pages;
    let capacity = Math.max(1, pages.texture ? 2 * pages.capacity : config.layers);
    while (capacity < layers) capacity *= 2;
    capacity = Math.min(capacity, max);
    const key = texturePageGroupKey(config);
    const budget = budgeted ? this.budgets[key] : undefined;
    if (budget !== undefined) {
      const perLayer = layerBytes(config);
      capacity = Math.min(capacity, Math.floor(budget / perLayer));
      if (capacity < layers) {
        throw new RangeError(
          `Texture Page Group ${key} needs ${layers * perLayer} bytes, more than its Residency Budget of ${budget}.`,
        );
      }
    }
    const texture = this.#pagesOf(group, capacity);
    const { mipLevelCount } = texture;
    const old = pages.texture;
    if (old) {
      const encoder = device.createCommandEncoder({ label: "icicle.texturePages.grow" });
      for (let mipLevel = 0; mipLevel < mipLevelCount; mipLevel++) {
        const size = Math.max(1, config.size >> mipLevel);
        encoder.copyTextureToTexture({ texture: old, mipLevel }, { texture, mipLevel }, [
          size,
          size,
          pages.capacity,
        ]);
      }
      device.queue.submit([encoder.finish()]);
      old.destroy();
    }
    pages.texture = texture;
    pages.capacity = capacity;
    this.#pagesVersion++;
    return texture;
  }

  #pagesOf(group: number, capacity: number): GPUTexture {
    const { config } = this.#pages[group] as Pages;
    return this.#session.createTexture({
      label: `icicle.texturePages.${group}`,
      format: config.format,
      size: [config.size, config.size, capacity],
      mipLevelCount: (config.usage ?? "wrap") === "wrap" ? Math.log2(config.size) + 1 : 1,
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC,
    });
  }

  /**
   * Shelf-packs an `atlas` group's images anew, tallest first, into fresh pages of the same layers,
   * copying each one's pixels with its border; false, changing nothing, when they do not fit.
   */
  #repack(group: number): boolean {
    const pages = this.#pages[group] as Pages;
    const { size } = pages.config;
    const regions = pages.images.map((entry) => region(size, entry));
    const height = (i: number) => (regions[i] as AtlasRegion).height;
    const order = regions.map((_, i) => i).sort((a, b) => height(b) - height(a));
    const shelves: Shelf[] = [];
    const tops: number[] = [];
    const spots: Spot[] = [];
    for (const i of order) {
      const { width, height } = regions[i] as AtlasRegion;
      const spot = shelve(shelves, tops, size, pages.capacity, width, height);
      if (!spot) return false;
      spots[i] = spot;
    }
    const texture = this.#pagesOf(group, pages.capacity);
    const encoder = this.#session.device.createCommandEncoder({
      label: "icicle.texturePages.repack",
    });
    const moves = new Map<TextureTableEntry, TextureTableEntry>();
    pages.images.forEach((entry, i) => {
      const from = regions[i] as AtlasRegion;
      const to = spots[i] as Spot;
      encoder.copyTextureToTexture(
        { texture: pages.texture as GPUTexture, origin: [from.x, from.y, from.layer] },
        { texture, origin: [to.x, to.y, to.layer] },
        [from.width, from.height],
      );
      const { x, y } = entry.rect as UvRect;
      const rect = {
        ...(entry.rect as UvRect),
        x: x + (to.x - from.x) / size,
        y: y + (to.y - from.y) / size,
      };
      moves.set(entry, { ...entry, layer: to.layer, rect });
    });
    this.#session.device.queue.submit([encoder.finish()]);
    pages.texture?.destroy();
    pages.texture = texture;
    this.#pagesVersion++;
    pages.shelves.splice(0, Infinity, ...shelves);
    pages.tops.splice(0, Infinity, ...tops);
    pages.holes.length = 0;
    pages.images.splice(0, Infinity, ...pages.images.map((e) => moves.get(e) as TextureTableEntry));
    if (this.#white) this.#white = moves.get(this.#white) ?? this.#white;
    if (this.#magenta) this.#magenta = moves.get(this.#magenta) ?? this.#magenta;
    this.onRepack?.(moves);
    return true;
  }
}

interface Spot {
  readonly layer: number;
  readonly x: number;
  readonly y: number;
}

/**
 * Where a `width`×`height` region goes: on the first shelf with room, else on a new shelf in the
 * first of `layers` pages with room below its shelves; undefined when none has room.
 */
function shelve(
  shelves: Shelf[],
  tops: number[],
  size: number,
  layers: number,
  width: number,
  height: number,
): Optional<Spot> {
  let shelf = shelves.find((s) => s.height >= height && size - s.x >= width);
  if (!shelf) {
    let layer = tops.findIndex((top) => top + height <= size);
    if (layer < 0) {
      if (tops.length >= layers) return undefined;
      layer = tops.push(0) - 1;
    }
    shelf = { layer, y: tops[layer] as number, height, x: 0 };
    tops[layer] = shelf.y + height;
    shelves.push(shelf);
  }
  const x = shelf.x;
  shelf.x += width;
  return { layer: shelf.layer, x, y: shelf.y };
}

/** An atlas image's region of a `size` page, in pixels with its border. */
function region(size: number, { layer, sampler, rect }: TextureTableEntry): AtlasRegion {
  // Linear filtering reads one pixel further than nearest.
  const border = sampler.startsWith("nearest") ? 1 : 2;
  const { x, y, width, height } = rect as UvRect;
  return {
    layer,
    x: x * size - border,
    y: y * size - border,
    width: width * size + 2 * border,
    height: height * size + 2 * border,
  };
}

function sampleLibrary(groupCount: number, bindGroup: number): ShaderLibrary {
  const at = (binding: number) => `@group(${bindGroup}) @binding(${binding})`;
  const samplers = samplerKinds.map((kind) => kind.replace("-", "_"));
  const pages = Array.from({ length: groupCount }, (_, i) => `page_group_${i}`);
  // The last case is `default`, so every switch returns.
  const cases = (bodies: readonly string[]) =>
    bodies
      .map((body, i) => `    ${i === bodies.length - 1 ? "default" : `case ${i}u`}: { ${body} }`)
      .join("\n");
  return {
    name: "icicle_texture",
    edition: "2026_pre",
    modules: {
      "./lib.wesl": /* wgsl */ `
${at(0)} var<storage, read> texture_table: array<vec4u>;
${samplers.map((s, i) => `${at(1 + i)} var ${s}: sampler;`).join("\n")}
${pages.map((page, i) => `${at(firstPageBinding + i)} var ${page}: texture_2d_array<f32>;`).join("\n")}

fn sample_page(page: texture_2d_array<f32>, kind: u32, uv: vec2f, layer: u32, ddx: vec2f, ddy: vec2f) -> vec4f {
  switch kind {
${cases(samplers.map((s) => `return textureSampleGrad(page, ${s}, uv, layer, ddx, ddy);`))}
  }
}

// Gradients are explicit because the switch over page groups is not uniform control flow.
fn sample(handle: u32, uv: vec2f, ddx: vec2f, ddy: vec2f) -> vec4f {
  if (handle == 0u) { return vec4f(1.0); }
  let entry = texture_table[2u * handle];
  let rect = bitcast<vec4f>(texture_table[2u * handle + 1u]);
  let at = rect.xy + uv * rect.zw;
  let dx = ddx * rect.zw;
  let dy = ddy * rect.zw;
  switch entry.x {
${cases(pages.map((page) => `return sample_page(${page}, entry.z, at, entry.y, dx, dy);`))}
  }
}
`,
    },
  };
}
