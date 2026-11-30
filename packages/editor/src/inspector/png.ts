import type { RgbaImage } from "@icicle-engine/ui";
import { decode } from "fast-png";

/** The pixels of a base64 PNG as `render.thumbnail` inlines it; throws unless it is 8-bit RGBA. */
export function pngPixels(base64: string): RgbaImage {
  const png = decode(Uint8Array.from(atob(base64), (c) => c.charCodeAt(0)));
  if (png.channels !== 4 || png.depth !== 8) throw new Error("Only 8-bit RGBA PNGs are read.");
  return { width: png.width, height: png.height, data: png.data as Uint8Array };
}
