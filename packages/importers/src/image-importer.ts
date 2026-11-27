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
import { convertIndexedToRgb, decode as decodePng, hasPngSignature } from "fast-png";
import jpeg from "jpeg-js";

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

/** RGBA8 rows from the top, whatever the PNG's color type and bit depth. */
function decodePngImage(bytes: Uint8Array): Image {
  const png = decodePng(bytes);
  const { width, height } = png;
  let data = png.data;
  let channels = png.channels;
  if (png.palette) {
    data = convertIndexedToRgb(png);
    channels = png.palette[0]?.length ?? 3;
  } else if (png.depth === 16) {
    data = Uint8Array.from(data, (v) => v >> 8);
  } else if (png.depth < 8) {
    throw new Error(`PNGs of ${png.depth}-bit gray are not supported.`);
  }
  const out = new Uint8Array(width * height * 4);
  for (let p = 0; p < width * height; p++) {
    const at = p * channels;
    const gray = channels < 3;
    out[p * 4] = data[at] as number;
    out[p * 4 + 1] = data[gray ? at : at + 1] as number;
    out[p * 4 + 2] = data[gray ? at : at + 2] as number;
    out[p * 4 + 3] = channels % 2 === 0 ? (data[at + channels - 1] as number) : 255;
  }
  return { width, height, data: out };
}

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

/** Float RGBA with color in linear light, so filtering averages light, not encoded values. */
function toLinear(data: Uint8Array, srgb: boolean): Float32Array {
  const out = new Float32Array(data.length);
  for (let i = 0; i < data.length; i++) {
    const v = data[i] as number;
    out[i] = srgb && (i & 3) !== 3 ? (srgbToLinear[v] as number) : v / 255;
  }
  return out;
}

function fromLinear(pixels: Float32Array, srgb: boolean): Uint8Array {
  const out = new Uint8Array(pixels.length);
  for (let i = 0; i < pixels.length; i++) {
    const v = Math.min(Math.max(pixels[i] as number, 0), 1);
    out[i] =
      srgb && (i & 3) !== 3
        ? (linearToSrgb[Math.round(v * linearSteps)] as number)
        : Math.round(v * 255);
  }
  return out;
}

/** The image resampled to size × size, sampling texel centers. */
function resample(image: Image, size: number, nearest: boolean, srgb: boolean): Uint8Array {
  const { width, height, data } = image;
  const out = new Uint8Array(size * size * 4);
  if (nearest) {
    for (let y = 0; y < size; y++) {
      const row = Math.floor(((y + 0.5) * height) / size) * width;
      for (let x = 0; x < size; x++) {
        const from = (row + Math.floor(((x + 0.5) * width) / size)) * 4;
        out.set(data.subarray(from, from + 4), (y * size + x) * 4);
      }
    }
    return out;
  }
  // shortcut: bilinear, which aliases when shrinking by more than 2×; filter wider if big sources look noisy.
  const src = toLinear(data, srgb);
  const dst = new Float32Array(out.length);
  const clamp = (v: number, n: number) => Math.min(Math.max(v, 0), n - 1);
  for (let y = 0; y < size; y++) {
    const fy = ((y + 0.5) * height) / size - 0.5;
    const ty = fy - Math.floor(fy);
    const r0 = clamp(Math.floor(fy), height) * width;
    const r1 = clamp(Math.floor(fy) + 1, height) * width;
    for (let x = 0; x < size; x++) {
      const fx = ((x + 0.5) * width) / size - 0.5;
      const tx = fx - Math.floor(fx);
      const c0 = clamp(Math.floor(fx), width);
      const c1 = clamp(Math.floor(fx) + 1, width);
      const [a, b, c, d] = [(r0 + c0) * 4, (r0 + c1) * 4, (r1 + c0) * 4, (r1 + c1) * 4];
      for (let k = 0; k < 4; k++) {
        const top = (src[a + k] as number) * (1 - tx) + (src[b + k] as number) * tx;
        const bottom = (src[c + k] as number) * (1 - tx) + (src[d + k] as number) * tx;
        dst[(y * size + x) * 4 + k] = top * (1 - ty) + bottom * ty;
      }
    }
  }
  return fromLinear(dst, srgb);
}

/** Level 0 at its Size Tier, then each next level averaging 2×2 texels in linear light, down to 1×1. */
function wrapLevels(image: Image, nearest: boolean, srgb: boolean): Uint8Array[] {
  const longest = Math.max(image.width, image.height);
  const tier = Math.min(Math.max(2 ** Math.round(Math.log2(longest)), 256), 2048);
  const same = image.width === tier && image.height === tier;
  const levels = [same ? image.data : resample(image, tier, nearest, srgb)];
  let prev = toLinear(levels[0] as Uint8Array, srgb);
  for (let size = tier / 2; size >= 1; size /= 2) {
    const next = new Float32Array(size * size * 4);
    const stride = size * 8;
    for (let y = 0; y < size; y++) {
      for (let x = 0; x < size; x++) {
        const at = y * 2 * stride + x * 8;
        for (let k = 0; k < 4; k++) {
          const sum =
            (prev[at + k] as number) +
            (prev[at + 4 + k] as number) +
            (prev[at + stride + k] as number) +
            (prev[at + stride + 4 + k] as number);
          next[(y * size + x) * 4 + k] = sum / 4;
        }
      }
    }
    levels.push(fromLinear(next, srgb));
    prev = next;
  }
  return levels;
}

function decodeImage(bytes: Uint8Array): Image {
  if (hasPngSignature(bytes)) return decodePngImage(bytes);
  const { width, height, data } = jpeg.decode(bytes, { useTArray: true, formatAsRGBA: true });
  return { width, height, data };
}

interface BakeTextureOptions {
  readonly colorSpace: "srgb" | "linear";
  readonly usage: TextureUsage;
  readonly sampler: SamplerKind;
  readonly pixelsPerUnit?: Optional<number>;
  readonly anchor?: Optional<readonly [number, number]>;
  readonly nineSlice?: Optional<readonly [number, number, number, number]>;
}

function bakeTexture(image: Image, options: BakeTextureOptions): Uint8Array {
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
      ? wrapLevels(image, sampler.startsWith("nearest"), colorSpace === "srgb")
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
export function bakeWrappedTexture(
  bytes: Uint8Array,
  colorSpace: "srgb" | "linear",
  sampler: SamplerKind,
): Uint8Array {
  return bakeTexture(decodeImage(bytes), { colorSpace, usage: "wrap", sampler });
}

/** PNG and JPEG images, decoded in pure JS so every Host imports the same pixels. */
export const imageImporter: DefinedImporter<ImageSettings> = defineImporter({
  id: "icicle.image",
  version: 1,
  extensions: [".png", ".jpg", ".jpeg"],
  produces: ["icicle.texture"],
  settings: imageSettings,
  defaults: { colorSpace: "srgb", pixelsPerUnit: 100, anchor: [0.5, 0.5] },
  async import(ctx) {
    const s = ctx.settings;
    const invalid = (why: string) =>
      new Error(`Import Settings of "${ctx.path}" are invalid: ${why}.`);
    if (s.pixelsPerUnit <= 0) throw invalid("pixelsPerUnit must be positive");
    const image = decodeImage(await ctx.read(ctx.path));
    const { width, height } = image;

    const square = width === height && (width & (width - 1)) === 0;
    const usage = s.usage ?? (square ? "wrap" : "atlas");
    const sampler = s.sampler ?? (usage === "wrap" ? "linear-repeat" : "linear-clamp");
    const assets: Record<string, Uint8Array> = {
      "": bakeTexture(image, {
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
      assets[name] = bakeTexture(frame, {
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
