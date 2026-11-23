/** 8-bit RGBA pixels, rows top to bottom. */
export interface Rgba {
  readonly width: number;
  readonly height: number;
  readonly data: Uint8Array;
}

/** The longest side of a `render.screenshot` preview, in pixels. */
export const previewSize = 256;

/** The image box-filtered down so its longer side fits `previewSize`; a smaller one as it is. */
export function shrink(image: Rgba): Rgba {
  const scale = previewSize / Math.max(image.width, image.height);
  if (scale >= 1) return image;
  return resize(
    image,
    Math.max(1, Math.round(image.width * scale)),
    Math.max(1, Math.round(image.height * scale)),
  );
}

/** The image box-filtered to `w`×`h`; each output pixel averages the source pixels it covers, at least one. */
export function resize(image: Rgba, w: number, h: number): Rgba {
  const { width, height, data } = image;
  const out = new Uint8Array(w * h * 4);
  const span = (i: number, from: number, to: number) => {
    const start = Math.floor((i * from) / to);
    return [start, Math.max(start + 1, Math.floor(((i + 1) * from) / to))] as const;
  };
  for (let y = 0; y < h; y++) {
    const [y0, y1] = span(y, height, h);
    for (let x = 0; x < w; x++) {
      const [x0, x1] = span(x, width, w);
      const sum = [0, 0, 0, 0];
      for (let sy = y0; sy < y1; sy++) {
        for (let sx = x0; sx < x1; sx++) {
          for (let c = 0; c < 4; c++)
            sum[c] = (sum[c] as number) + (data[(sy * width + sx) * 4 + c] as number);
        }
      }
      const n = (y1 - y0) * (x1 - x0);
      out.set(
        sum.map((s) => Math.round(s / n)),
        (y * w + x) * 4,
      );
    }
  }
  return { width: w, height: h, data: out };
}

/** 32-bit FNV-1a of `bytes`, as 8 hex digits. */
export function fnv1a(bytes: Uint8Array): string {
  let hash = 0x811c9dc5;
  for (const byte of bytes) hash = Math.imul(hash ^ byte, 0x01000193);
  return (hash >>> 0).toString(16).padStart(8, "0");
}

const crcTable = Array.from({ length: 256 }, (_, n) => {
  let c = n;
  for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
  return c >>> 0;
});

function chunk(type: string, body: Uint8Array): Uint8Array {
  const out = new Uint8Array(12 + body.length);
  const view = new DataView(out.buffer);
  view.setUint32(0, body.length);
  for (let i = 0; i < 4; i++) out[4 + i] = type.charCodeAt(i);
  out.set(body, 8);
  let c = 0xffffffff;
  for (const b of out.subarray(4, 8 + body.length)) {
    c = (crcTable[(c ^ b) & 0xff] as number) ^ (c >>> 8);
  }
  view.setUint32(8 + body.length, (c ^ 0xffffffff) >>> 0);
  return out;
}

/** An 8-bit RGBA PNG of the image, every row unfiltered, as base64. */
export async function pngBase64({ width, height, data }: Rgba): Promise<string> {
  const header = new Uint8Array(13);
  new DataView(header.buffer).setUint32(0, width);
  new DataView(header.buffer).setUint32(4, height);
  header.set([8, 6, 0, 0, 0], 8);
  const stride = width * 4;
  const rows = new Uint8Array((stride + 1) * height);
  for (let y = 0; y < height; y++) {
    rows.set(data.subarray(y * stride, (y + 1) * stride), y * (stride + 1) + 1);
  }
  const deflated = new Blob([rows]).stream().pipeThrough(new CompressionStream("deflate"));
  const parts = [
    new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk("IHDR", header),
    chunk("IDAT", new Uint8Array(await new Response(deflated).arrayBuffer())),
    chunk("IEND", new Uint8Array()),
  ];
  let binary = "";
  for (const part of parts) for (const b of part) binary += String.fromCharCode(b);
  return btoa(binary);
}
