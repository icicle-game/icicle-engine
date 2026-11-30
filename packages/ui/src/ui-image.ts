import type { Optional, WindowTextures } from "@icicle-engine/core";
import type { DeviceRect, Sides } from "./paint.ts";
import type { UiColor, UiNineSlice } from "./ui-tree.ts";

/** 8-bit straight-alpha RGBA pixels, row by row from the top. */
export interface RgbaImage {
  readonly width: number;
  readonly height: number;
  /** `width * height * 4` bytes. */
  readonly data: Uint8Array;
}

/** What an image node shows: a texture, another App's Window Texture, or pixels it uploads. */
export type UiImageSource =
  | { readonly texture: GPUTexture }
  | { readonly windowTexture: { readonly app: string; readonly window: string } }
  /** Uploaded once per `cacheKey`; a new picture needs a new key. */
  | { readonly pixels: RgbaImage; readonly cacheKey: string };

export type UiImageFit = "fill" | "contain" | "cover" | "none";

export interface UiImage {
  readonly source: UiImageSource;
  /** Defaults to `"fill"`. */
  readonly fit?: Optional<UiImageFit>;
  /** `"auto"` (the default) samples nearest at one texel per device pixel, linear otherwise. */
  readonly sampling?: Optional<"auto" | "linear" | "nearest">;
  /** Ignores the texture's alpha; always true for a Window Texture. */
  readonly opaque?: Optional<boolean>;
  /** Multiplies the image; white by default. */
  readonly tint?: Optional<UiColor>;
  readonly nineSlice?: Optional<UiNineSlice>;
}

/** Finds the texture an image source shows this frame, if it has one. */
export interface UiImageResolver {
  resolve(source: UiImageSource): Optional<GPUTexture>;
}

/** Frames an uploaded image may go undrawn before its texture is released. */
const KEEP_FRAMES = 120;

/**
 * A Surface's image resolver: Window Textures come from `windowTextures` (none without it), and
 * pixels upload once per cache key and stay until they go 120 frames undrawn.
 */
export class UiImageCache implements UiImageResolver {
  readonly #device: GPUDevice;
  readonly #windowTextures: Optional<WindowTextures>;
  readonly #uploads = new Map<string, { texture: GPUTexture; drawn: number }>();
  #frame = 0;

  constructor(device: GPUDevice, windowTextures?: Optional<WindowTextures>) {
    this.#device = device;
    this.#windowTextures = windowTextures;
  }

  resolve(source: UiImageSource): Optional<GPUTexture> {
    if ("texture" in source) return source.texture;
    if ("windowTexture" in source) {
      return this.#windowTextures?.get(source.windowTexture.app, source.windowTexture.window);
    }
    let upload = this.#uploads.get(source.cacheKey);
    if (!upload) {
      const { width, height, data } = source.pixels;
      const texture = this.#device.createTexture({
        label: `icicle.ui.image:${source.cacheKey}`,
        size: [width, height],
        format: "rgba8unorm",
        usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
      });
      this.#device.queue.writeTexture({ texture }, data, { bytesPerRow: width * 4 }, [
        width,
        height,
      ]);
      upload = { texture, drawn: this.#frame };
      this.#uploads.set(source.cacheKey, upload);
    }
    upload.drawn = this.#frame;
    return upload.texture;
  }

  /** Ends a frame, releasing the uploads it and the 119 frames before it did not draw. */
  endFrame(): void {
    for (const [key, { texture, drawn }] of this.#uploads) {
      if (this.#frame - drawn >= KEEP_FRAMES) {
        texture.destroy();
        this.#uploads.delete(key);
      }
    }
    this.#frame++;
  }

  destroy(): void {
    for (const { texture } of this.#uploads.values()) texture.destroy();
    this.#uploads.clear();
  }
}

/**
 * Where an image of `size` texels lands in `box` (device pixels) under `fit`: the drawn
 * rectangle, inside the box, and the part of the image it shows. The image's placement rounds
 * onto whole device pixels, so `texelExact` (one texel per device pixel) leaves no half texel.
 */
export function fitImage(
  box: DeviceRect,
  [tw, th]: readonly [number, number],
  fit: UiImageFit,
): { readonly rect: DeviceRect; readonly uv: Sides; readonly texelExact: boolean } {
  const [bx, by, bw, bh] = box;
  let sx = bw / tw;
  let sy = bh / th;
  if (fit === "contain") sx = sy = Math.min(sx, sy);
  else if (fit === "cover") sx = sy = Math.max(sx, sy);
  else if (fit === "none") sx = sy = 1;
  const x0 = Math.round(bx + (bw - tw * sx) / 2);
  const y0 = Math.round(by + (bh - th * sy) / 2);
  const dw = Math.round(bx + (bw + tw * sx) / 2) - x0;
  const dh = Math.round(by + (bh + th * sy) / 2) - y0;
  const left = Math.max(bx, x0);
  const top = Math.max(by, y0);
  const right = Math.min(bx + bw, x0 + dw);
  const bottom = Math.min(by + bh, y0 + dh);
  return {
    rect: [left, top, right - left, bottom - top],
    uv: [(left - x0) / dw, (top - y0) / dh, (right - x0) / dw, (bottom - y0) / dh],
    texelExact: dw === tw && dh === th,
  };
}
