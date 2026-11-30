import { expect, test } from "vitest";
import { pngPixels } from "./png.ts";

/** A 2 x 1 RGBA PNG, unfiltered, as the engine's Thumbnails are written; the CRCs are left zero. */
async function png(): Promise<string> {
  const chunk = (type: string, data: Uint8Array) => {
    const out = new Uint8Array(12 + data.length);
    new DataView(out.buffer).setUint32(0, data.length);
    out.set(
      [...type].map((c) => c.charCodeAt(0)),
      4,
    );
    out.set(data, 8);
    return out;
  };
  const header = new Uint8Array([0, 0, 0, 2, 0, 0, 0, 1, 8, 6, 0, 0, 0]);
  const rows = new Uint8Array([0, 255, 0, 0, 255, 0, 0, 255, 128]);
  const deflated = new Blob([rows]).stream().pipeThrough(new CompressionStream("deflate"));
  const idat = new Uint8Array(await new Response(deflated).arrayBuffer());
  const bytes = [
    new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk("IHDR", header),
    chunk("IDAT", idat.subarray(0, 4)),
    chunk("IDAT", idat.subarray(4)),
    chunk("IEND", new Uint8Array()),
  ].flatMap((part) => [...part]);
  return btoa(String.fromCharCode(...bytes));
}

test("a base64 RGBA PNG reads as its size and pixels, its IDAT chunks joined", async () => {
  const image = pngPixels(await png());
  expect([image.width, image.height]).toEqual([2, 1]);
  expect([...image.data]).toEqual([255, 0, 0, 255, 0, 0, 255, 128]);
});
