import {
  type DefinedImporter,
  defineImporter,
  type Optional,
  type Schema,
  schema,
} from "@icicle-engine/core";
import {
  encodeBakedTexture,
  type SamplerKind,
  samplerKinds,
  type TextureUsage,
} from "@icicle-engine/render";
import { copyIn, withImportWasm } from "./import-wasm.ts";

interface Image {
  readonly width: number;
  readonly height: number;
  /** RGBA8 rows from the top. */
  readonly data: Uint8Array;
}

const numbers = (n: number): Schema<number[]> =>
  schema.raw({ type: "array", items: { type: "number" }, minItems: n, maxItems: n }, (v, path) =>
    Array.isArray(v) && v.length === n && v.every((x) => Number.isFinite(x))
      ? undefined
      : { path, message: `must be ${n} numbers` },
  );

/** Import Settings of a PNG or JPEG. */
export interface ImageSettings {
  readonly colorSpace: "srgb" | "linear";
  /** Defaults to `wrap` for square power-of-two images, `atlas` otherwise. */
  readonly usage?: Optional<TextureUsage>;
  /** Defaults to `linear-repeat` for `wrap`, `linear-clamp` otherwise. */
  readonly sampler?: Optional<SamplerKind>;
  readonly pixelsPerUnit: number;
  /** Fractions of the image; `[0.5, 0.5]` is its center. */
  readonly anchor: number[];
  /** Margins in pixels: left, top, right, bottom. */
  readonly nineSlice?: Optional<number[]>;
  /** Sprite sheet frames, each imported as the Texture `#frame/<name>`. */
  readonly slices?: Optional<ImageSlice[]>;
}

export interface ImageSlice {
  readonly name: string;
  /** x, y, width, height in pixels. */
  readonly rect: number[];
  /** Defaults to the center. */
  readonly anchor?: Optional<number[]>;
  readonly nineSlice?: Optional<number[]>;
}

const imageSettings: Schema<ImageSettings> = schema.object({
  colorSpace: schema.enum("srgb", "linear"),
  usage: schema.optional(schema.enum("wrap", "atlas")),
  sampler: schema.optional(schema.enum(...samplerKinds)),
  pixelsPerUnit: schema.number(),
  anchor: numbers(2),
  nineSlice: schema.optional(numbers(4)),
  slices: schema.optional(
    schema.array(
      schema.object({
        name: schema.string(),
        rect: numbers(4),
        anchor: schema.optional(numbers(2)),
        nineSlice: schema.optional(numbers(4)),
      }),
    ),
  ),
});

const srgbToLinear = Float32Array.from({ length: 256 }, (_, i) => {
  const c = i / 255;
  return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
});
// Fine enough that every 8-bit sRGB value round-trips; far cheaper than a power per texel.
const linearSteps = 65535;
const linearToSrgb = Uint8Array.from({ length: linearSteps + 1 }, (_, i) => {
  const v = i / linearSteps;
  return Math.round((v <= 0.0031308 ? v * 12.92 : 1.055 * v ** (1 / 2.4) - 0.055) * 255);
});

/** The pixels of a PNG or JPEG. */
async function decodeImage(name: string, bytes: Uint8Array): Promise<Image> {
  return withImportWasm(`"${name}" cannot be decoded`, (wasm) => {
    const at = copyIn(wasm, bytes);
    const pixels = wasm.image_decode(at, bytes.length) >>> 0;
    wasm.release(at);
    const [width, height] = [wasm.image_width(), wasm.image_height()];
    const data = new Uint8Array(wasm.memory.buffer, pixels, width * height * 4).slice();
    wasm.release(pixels);
    return { width, height, data };
  });
}

/** Level 0 at its Size Tier, then each next level averaging 2×2 texels in linear light, down to 1×1. */
async function wrapLevels(image: Image, nearest: boolean, srgb: boolean): Promise<Uint8Array[]> {
  const { width, height, data } = image;
  const longest = Math.max(width, height);
  const tier = Math.min(Math.max(2 ** Math.round(Math.log2(longest)), 256), 2048);
  const sizes: number[] = [];
  for (let size = tier; size >= 1; size /= 2) sizes.push(size);
  return withImportWasm("A mip chain cannot be made", (wasm) => {
    const { buffer } = wasm.memory;
    new Float32Array(buffer, wasm.linear_of_srgb(), srgbToLinear.length).set(srgbToLinear);
    new Uint8Array(buffer, wasm.srgb_of_linear(), linearToSrgb.length).set(linearToSrgb);
    const at = copyIn(wasm, data);
    // shortcut: bilinear, which aliases when shrinking by more than 2×; filter wider if big sources look noisy.
    const chain = wasm.mip_chain(at, width, height, tier, Number(nearest), Number(srgb)) >>> 0;
    wasm.release(at);
    let from = chain;
    const levels = sizes.map((size) => {
      const level = new Uint8Array(wasm.memory.buffer, from, size * size * 4).slice();
      from += level.length;
      return level;
    });
    wasm.release(chain);
    return levels;
  });
}

interface BakeTextureOptions {
  readonly colorSpace: "srgb" | "linear";
  readonly usage: TextureUsage;
  readonly sampler: SamplerKind;
  readonly pixelsPerUnit?: Optional<number>;
  readonly anchor?: Optional<readonly [number, number]>;
  readonly nineSlice?: Optional<readonly [number, number, number, number]>;
}

async function bakeTexture(image: Image, options: BakeTextureOptions): Promise<Uint8Array> {
  const {
    colorSpace,
    usage,
    sampler,
    pixelsPerUnit = 100,
    anchor = [0.5, 0.5] as const,
    nineSlice,
  } = options;
  const levels =
    usage === "wrap"
      ? await wrapLevels(image, sampler.startsWith("nearest"), colorSpace === "srgb")
      : [image.data];
  const size = usage === "wrap" ? Math.sqrt((levels[0] as Uint8Array).length / 4) : 0;
  return encodeBakedTexture({
    colorSpace,
    usage,
    sampler,
    sourceSize: [image.width, image.height],
    pixelsPerUnit,
    anchor,
    ...(nineSlice && { nineSlice }),
    width: size || image.width,
    height: size || image.height,
    levels,
  });
}

/** A PNG or JPEG as a Texture placed as a whole Texture Page, with mips, as 3D Materials sample it. */
export async function bakeWrappedTexture(
  name: string,
  bytes: Uint8Array,
  colorSpace: "srgb" | "linear",
  sampler: SamplerKind,
): Promise<Uint8Array> {
  return bakeTexture(await decodeImage(name, bytes), { colorSpace, usage: "wrap", sampler });
}

/** PNG and JPEG images, decoded by the engine's own code so every Host imports the same pixels. */
export const imageImporter: DefinedImporter<ImageSettings> = defineImporter({
  id: "icicle.image",
  version: 3,
  extensions: [".png", ".jpg", ".jpeg"],
  produces: ["icicle.texture"],
  settings: imageSettings,
  defaults: { colorSpace: "srgb", pixelsPerUnit: 100, anchor: [0.5, 0.5] },
  async import(ctx) {
    const s = ctx.settings;
    const invalid = (why: string) =>
      new Error(`Import Settings of "${ctx.path}" are invalid: ${why}.`);
    if (s.pixelsPerUnit <= 0) throw invalid("pixelsPerUnit must be positive");
    const image = await decodeImage(ctx.path, await ctx.read(ctx.path));
    const { width, height } = image;

    const square = width === height && (width & (width - 1)) === 0;
    const usage = s.usage ?? (square ? "wrap" : "atlas");
    const sampler = s.sampler ?? (usage === "wrap" ? "linear-repeat" : "linear-clamp");
    const assets: Record<string, Uint8Array> = {
      "": await bakeTexture(image, {
        colorSpace: s.colorSpace,
        usage,
        sampler,
        pixelsPerUnit: s.pixelsPerUnit,
        anchor: s.anchor as [number, number],
        nineSlice: s.nineSlice as Optional<[number, number, number, number]>,
      }),
    };
    for (const [i, slice] of (s.slices ?? []).entries()) {
      const at = `slices[${i}]`;
      const name = `frame/${slice.name}`;
      if (/[#:\\]/.test(slice.name)) {
        throw invalid(`${at}.name "${slice.name}" cannot hold "#", ":" or "\\"`);
      }
      if (name in assets) throw invalid(`${at}.name "${slice.name}" is taken`);
      const [x, y, w, h] = slice.rect as [number, number, number, number];
      const inside = x >= 0 && y >= 0 && w > 0 && h > 0 && x + w <= width && y + h <= height;
      if (!inside || !slice.rect.every(Number.isInteger)) {
        throw invalid(`${at}.rect must lie within the ${width}×${height} image`);
      }
      const data = new Uint8Array(w * h * 4);
      for (let row = 0; row < h; row++) {
        const from = ((y + row) * width + x) * 4;
        data.set(image.data.subarray(from, from + w * 4), row * w * 4);
      }
      const frame = { width: w, height: h, data };
      assets[name] = await bakeTexture(frame, {
        colorSpace: s.colorSpace,
        usage: "atlas",
        sampler: s.sampler ?? "linear-clamp",
        pixelsPerUnit: s.pixelsPerUnit,
        anchor: slice.anchor as Optional<[number, number]>,
        nineSlice: slice.nineSlice as Optional<[number, number, number, number]>,
      });
    }
    return assets;
  },
});
