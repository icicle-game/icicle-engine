import { loadTextEngine } from "@icicle-engine/text";
import { describe, expect, test, vi } from "vitest";
import { UiImageFlag, UiInstanceList, UiPrimitive } from "./paint.ts";
import { GlyphAtlas } from "./text/glyph-atlas.ts";
import { fitImage, type UiImage, UiImageCache } from "./ui-image.ts";
import { UiTree } from "./ui-tree.ts";

const engine = await loadTextEngine();

/** The image instance a `width` x `height` node showing `image` paints at scale `s`. */
function paintImage(image: UiImage, width: number, height: number, s: number) {
  const list = new UiInstanceList();
  const tree = new UiTree({
    key: "root",
    children: [{ key: "image", image, style: { width, height } }],
  });
  const resolver = {
    resolve: (src: UiImage["source"]) => ("texture" in src ? src.texture : undefined),
  };
  tree.paint(list, {
    width: 200,
    height: 200,
    scale: s,
    atlas: new GlyphAtlas(engine),
    images: resolver,
  });
  const u32 = new Uint32Array(list.instances.buffer, 0, list.count * 32);
  const i = Array.from({ length: list.count }, (_, n) => n).find(
    (n) => ((u32[n * 32 + 20] as number) & 0xff) === UiPrimitive.image,
  );
  if (i === undefined) throw new Error("no image instance");
  return {
    rect: [...new Float32Array(list.instances.buffer, i * 128, 4)],
    nearest: (((u32[i * 32 + 20] as number) >> 8) & UiImageFlag.nearest) !== 0,
  };
}

describe("image sampling", () => {
  const texture = { width: 30, height: 20 } as GPUTexture;

  test("auto samples nearest exactly when the node's snapped device size is the texture's", () => {
    // 20 x 13.34 logical pixels at 1.5x snap to 30 x 20 device pixels.
    expect(paintImage({ source: { texture } }, 20, 13.34, 1.5)).toEqual({
      rect: [0, 0, 30, 20],
      nearest: true,
    });
    expect(paintImage({ source: { texture } }, 20, 20, 1.5).nearest).toBe(false);
  });

  test("an explicit sampling wins over auto", () => {
    expect(paintImage({ source: { texture }, sampling: "linear" }, 30, 20, 1).nearest).toBe(false);
    expect(paintImage({ source: { texture }, sampling: "nearest" }, 60, 40, 1).nearest).toBe(true);
  });
});

describe("image fit", () => {
  test("fill stretches the whole image over the box, one texel per pixel only at the box's size", () => {
    expect(fitImage([10, 20, 100, 50], [40, 20], "fill")).toEqual({
      rect: [10, 20, 100, 50],
      uv: [0, 0, 1, 1],
      texelExact: false,
    });
    expect(fitImage([10, 20, 100, 50], [100, 50], "fill").texelExact).toBe(true);
  });

  test("contain scales the whole image to fit inside the box, centered", () => {
    expect(fitImage([0, 0, 100, 50], [40, 40], "contain")).toEqual({
      rect: [25, 0, 50, 50],
      uv: [0, 0, 1, 1],
      texelExact: false,
    });
  });

  test("cover fills the box and crops the image's overflow evenly", () => {
    expect(fitImage([0, 0, 100, 50], [40, 40], "cover")).toEqual({
      rect: [0, 0, 100, 50],
      uv: [0, 0.25, 1, 0.75],
      texelExact: false,
    });
  });

  test("none centers the image at one texel per pixel and crops what overflows the box", () => {
    expect(fitImage([0, 0, 100, 50], [40, 60], "none")).toEqual({
      rect: [30, 0, 40, 50],
      uv: [0, 5 / 60, 1, 55 / 60],
      texelExact: true,
    });
    // An odd leftover rounds the image onto whole pixels rather than half a texel off.
    expect(fitImage([0, 0, 11, 10], [4, 10], "none").rect).toEqual([4, 0, 4, 10]);
  });
});

describe("image sources", () => {
  /** A device that records the textures it makes and the pixels written into them. */
  function fakeDevice() {
    const made: { size: unknown; destroyed: boolean; data?: unknown }[] = [];
    const device = {
      createTexture({ size }: { size: unknown }) {
        const t = { size, destroyed: false, destroy: () => (t.destroyed = true) };
        made.push(t);
        return t;
      },
      queue: {
        writeTexture({ texture }: { texture: { data?: unknown } }, data: unknown) {
          texture.data = data;
        },
      },
    } as unknown as GPUDevice;
    return { device, made };
  }
  const pixels = { width: 2, height: 1, data: new Uint8Array([1, 2, 3, 4, 5, 6, 7, 8]) };

  test("a texture shows itself and a Window Texture is looked up by App and Window", () => {
    const { device } = fakeDevice();
    const texture = { label: "t" } as GPUTexture;
    const shown = { label: "game" } as GPUTexture;
    const images = new UiImageCache(device, {
      get: (app, window) => (app === "game" && window === "main" ? shown : undefined),
    });
    expect(images.resolve({ texture })).toBe(texture);
    expect(images.resolve({ windowTexture: { app: "game", window: "main" } })).toBe(shown);
    expect(images.resolve({ windowTexture: { app: "game", window: "other" } })).toBeUndefined();
    expect(
      new UiImageCache(device).resolve({ windowTexture: { app: "game", window: "main" } }),
    ).toBeUndefined();
  });

  test("pixels upload once per cache key and are released after 120 frames undrawn", () => {
    vi.stubGlobal("GPUTextureUsage", { TEXTURE_BINDING: 0x04, COPY_DST: 0x02 });
    const { device, made } = fakeDevice();
    const images = new UiImageCache(device);
    const first = images.resolve({ pixels, cacheKey: "thumb:a" });
    expect(images.resolve({ pixels, cacheKey: "thumb:a" })).toBe(first);
    expect(made).toHaveLength(1);
    expect(made[0]).toMatchObject({ size: [2, 1], data: pixels.data });

    for (let i = 0; i < 119; i++) images.endFrame();
    expect(made[0]?.destroyed).toBe(false);
    // Drawn again: the 120 frames start over.
    expect(images.resolve({ pixels, cacheKey: "thumb:a" })).toBe(first);
    for (let i = 0; i < 119; i++) images.endFrame();
    expect(made[0]?.destroyed).toBe(false);
    // The frame it was drawn in and 119 more have ended; the 120th undrawn one releases it.
    images.endFrame();
    expect(made[0]?.destroyed).toBe(false);
    images.endFrame();
    expect(made[0]?.destroyed).toBe(true);

    expect(images.resolve({ pixels, cacheKey: "thumb:a" })).not.toBe(first);
    expect(made).toHaveLength(2);
    images.destroy();
    expect(made[1]?.destroyed).toBe(true);
  });
});
