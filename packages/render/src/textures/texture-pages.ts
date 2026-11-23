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
  /** The group image Views render into; its Texture Table group index follows the asset groups. */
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
  readonly bytes: { readonly used: number; readonly capacity: number; readonly budget?: number };
}

const firstPageBinding = 1 + samplerKinds.length;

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
 * pages, so Texture Table entries stay valid. Image Views render into a group of their own, so a
 * pass can render into one of its pages while sampling every asset page.
 */
export class TexturePages {
  /** Texture Table group index of the render-target group. */
  readonly renderTargetGroup: number;
  /**
   * `icicle_texture::sample(handle, uv, ddx, ddy) -> vec4f` samples a Texture Handle's region with
   * explicit gradients; handle 0 samples as white.
   */
  readonly library: ShaderLibrary;
  readonly #session: GpuSession;
  readonly #samplers: GPUSampler[];
  readonly #pages: Pages[];
  readonly #renderTargets: GPUTexture;
  // Stands in for a group with no Texture yet, and for the render-target group in a pass that renders into it.
  readonly #emptyPage: GPUTexture;
  #white: TextureTableEntry | undefined;
  #magenta: TextureTableEntry | undefined;
  /**
   * The Residency Budget in bytes of each group, by its `texturePageGroupKey`: a group never grows
   * past it, and one that would throws from `add`. The white and magenta placeholders fit regardless.
   */
  budgets: Readonly<Record<string, number>> = {};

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
    }));
    this.#renderTargets = page("renderTargets", renderTargets, GPUTextureUsage.RENDER_ATTACHMENT);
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
    this.library = sampleLibrary(groups.length + 1, bindGroup);
  }

  /** The page groups' textures by Texture Table group index; growing replaces one, so rebuild bind groups after `add`. */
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
    return { ...entry, size };
  }

  /** Frees a `wrap` Texture's page for reuse; an `atlas` image's region becomes a hole of its page. */
  remove({ group, layer, sampler, rect }: TextureTableEntry): void {
    const pages = this.#pages[group];
    if (!pages) return;
    if ((pages.config.usage ?? "wrap") === "wrap") {
      pages.free.push(layer);
      return;
    }
    // shortcut: holes are only recorded, never reused; repack the group's pages before it grows.
    const { size } = pages.config;
    const border = sampler.startsWith("nearest") ? 1 : 2;
    const { x, y, width, height } = rect as UvRect;
    pages.holes.push({
      layer,
      x: x * size - border,
      y: y * size - border,
      width: width * size + 2 * border,
      height: height * size + 2 * border,
    });
  }

  /** The regions of an `atlas` group's pages that removed images left, in pixels with their borders. */
  holes(group: number): readonly AtlasRegion[] {
    return this.#pages[group]?.holes ?? [];
  }

  /** Each asset group's use of the GPU, by Texture Table group index. */
  stats(): readonly TexturePageGroupStats[] {
    return this.#pages.map(({ config, capacity, free, used, tops }) => {
      const key = texturePageGroupKey(config);
      const layers = {
        used: (config.usage ?? "wrap") === "wrap" ? used - free.length : tops.length,
        capacity,
      };
      const per = layerBytes(config);
      const budget = this.budgets[key];
      const bytes = { used: layers.used * per, capacity: capacity * per };
      return { key, layers, bytes: budget === undefined ? bytes : { ...bytes, budget } };
    });
  }

  /**
   * Binds the Texture Table buffer, the samplers and every page group for `library`. A pass that
   * renders into a render-target page passes `sampleRenderTargets: false`, because a pass cannot
   * sample a texture it renders into; render-target handles then sample as transparent black.
   */
  bindGroup(
    layout: GPUBindGroupLayout,
    table: GPUBuffer,
    { sampleRenderTargets = true }: { readonly sampleRenderTargets?: boolean } = {},
  ): GPUBindGroup {
    const groups = this.groups.slice(0, this.renderTargetGroup);
    groups.push(sampleRenderTargets ? this.#renderTargets : this.#emptyPage);
    return this.#session.device.createBindGroup({
      label: "icicle.texturePages",
      layout,
      entries: [
        { binding: 0, resource: { buffer: table } },
        ...this.#samplers.map((resource, i) => ({ binding: 1 + i, resource })),
        ...groups.map((group, i) => ({
          binding: firstPageBinding + i,
          resource: group.createView({ dimension: "2d-array" }),
        })),
      ],
    });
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
    let shelf = pages.shelves.find((s) => s.height >= height && size - s.x >= width);
    if (!shelf) {
      let layer = pages.tops.findIndex((top) => top + height <= size);
      if (layer < 0) {
        layer = pages.tops.length;
        this.#reserve(group, layer + 1, budgeted);
        pages.tops.push(0);
      }
      shelf = { layer, y: pages.tops[layer] as number, height, x: 0 };
      pages.tops[layer] = shelf.y + height;
      pages.shelves.push(shelf);
    }
    const x = shelf.x;
    shelf.x += width;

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
      { texture: pages.texture as GPUTexture, origin: [x, shelf.y, shelf.layer] },
      pixels,
      { bytesPerRow: 4 * width },
      [width, height],
    );
    return {
      group,
      layer: shelf.layer,
      sampler: texture.sampler,
      rect: {
        x: (x + border) / size,
        y: (shelf.y + border) / size,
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
    const mipLevelCount = (config.usage ?? "wrap") === "wrap" ? Math.log2(config.size) + 1 : 1;
    const texture = this.#session.createTexture({
      label: `icicle.texturePages.${group}`,
      format: config.format,
      size: [config.size, config.size, capacity],
      mipLevelCount,
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC,
    });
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
    return texture;
  }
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
