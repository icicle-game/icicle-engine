import type { SamplerKind } from "./texture-table.ts";

/** How a Texture is placed: a whole Texture Page with mips (`wrap`), or a region of an atlas page. */
export type TextureUsage = "wrap" | "atlas";

/** A Texture's Baked Data: RGBA8 pixels, and how to place, sample and size them. */
export interface BakedTexture {
  readonly colorSpace: "srgb" | "linear";
  readonly usage: TextureUsage;
  readonly sampler: SamplerKind;
  /** The image's size in source pixels; divided by Pixels Per Unit, a Sprite's default size in meters. */
  readonly sourceSize: readonly [number, number];
  readonly pixelsPerUnit: number;
  /** The default Sprite anchor, in fractions of the image; `[0.5, 0.5]` is its center. */
  readonly anchor: readonly [number, number];
  /** Nine-slice margins in source pixels: left, top, right, bottom. */
  readonly nineSlice?: readonly [number, number, number, number];
  /** Size of level 0 in pixels. */
  readonly width: number;
  readonly height: number;
  /** RGBA8 rows from the top; level 0 first, each next level half as wide and high. */
  readonly levels: readonly Uint8Array[];
}

// Layout: u32 header length, the header as JSON, zero padding to 4 bytes, then every level's pixels.
export function encodeBakedTexture(texture: BakedTexture): Uint8Array {
  const { levels, ...rest } = texture;
  const header = new TextEncoder().encode(JSON.stringify({ ...rest, levelCount: levels.length }));
  const start = Math.ceil((4 + header.length) / 4) * 4;
  const out = new Uint8Array(start + levels.reduce((n, l) => n + l.length, 0));
  new DataView(out.buffer).setUint32(0, header.length, true);
  out.set(header, 4);
  let at = start;
  for (const level of levels) {
    out.set(level, at);
    at += level.length;
  }
  return out;
}

export function decodeBakedTexture(bytes: Uint8Array): BakedTexture {
  const length = new DataView(bytes.buffer, bytes.byteOffset).getUint32(0, true);
  const { levelCount, ...rest } = JSON.parse(
    new TextDecoder().decode(bytes.subarray(4, 4 + length)),
  ) as Omit<BakedTexture, "levels"> & { levelCount: number };
  let at = Math.ceil((4 + length) / 4) * 4;
  const levels = Array.from({ length: levelCount }, (_, i) => {
    const size = Math.max(1, rest.width >> i) * Math.max(1, rest.height >> i) * 4;
    at += size;
    return bytes.slice(at - size, at);
  });
  return { ...rest, levels };
}
