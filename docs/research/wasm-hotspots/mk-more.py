# ---- images (run by mk-variants.py, after its definitions)
p = "importers/src/image-importer.ts"
s = read(p)
# TS fix: typed loops, no float copy of level 0, resampling straight from bytes.
ts = s
a = ts.index("/** The image resampled to size")
b = ts.index("function decodeImage")
ts = ts[:a] + """const unit = Float32Array.from({ length: 256 }, (_, i) => i / 255);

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
  const color = srgb ? srgbToLinear : unit;
  const clamp = (v: number, n: number) => Math.min(Math.max(v, 0), n - 1);
  const c0 = new Int32Array(size);
  const c1 = new Int32Array(size);
  const txs = new Float64Array(size);
  for (let x = 0; x < size; x++) {
    const fx = ((x + 0.5) * width) / size - 0.5;
    txs[x] = fx - Math.floor(fx);
    c0[x] = clamp(Math.floor(fx), width) * 4;
    c1[x] = clamp(Math.floor(fx) + 1, width) * 4;
  }
  const line = new Float32Array(size * 4);
  for (let y = 0; y < size; y++) {
    const fy = ((y + 0.5) * height) / size - 0.5;
    const ty = fy - Math.floor(fy);
    const uy = 1 - ty;
    const r0 = clamp(Math.floor(fy), height) * width * 4;
    const r1 = clamp(Math.floor(fy) + 1, height) * width * 4;
    for (let x = 0; x < size; x++) {
      const tx = txs[x] as number;
      const ux = 1 - tx;
      const a = r0 + (c0[x] as number);
      const b = r0 + (c1[x] as number);
      const c = r1 + (c0[x] as number);
      const d = r1 + (c1[x] as number);
      const o = x * 4;
      for (let k = 0; k < 4; k++) {
        const table = k === 3 ? unit : color;
        const top = (table[data[a + k] as number] as number) * ux + (table[data[b + k] as number] as number) * tx;
        const bottom = (table[data[c + k] as number] as number) * ux + (table[data[d + k] as number] as number) * tx;
        line[o + k] = top * uy + bottom * ty;
      }
    }
    encodeInto(line, srgb, out, y * size * 4);
  }
  return out;
}

function encodeInto(pixels: Float32Array, srgb: boolean, out: Uint8Array, at: number): void {
  const n = pixels.length;
  for (let i = 0; i < n; i += 4) {
    if (srgb) {
      out[at + i] = linearToSrgb[(pixels[i] as number) * linearSteps + 0.5 | 0] as number;
      out[at + i + 1] = linearToSrgb[(pixels[i + 1] as number) * linearSteps + 0.5 | 0] as number;
      out[at + i + 2] = linearToSrgb[(pixels[i + 2] as number) * linearSteps + 0.5 | 0] as number;
    } else {
      out[at + i] = (pixels[i] as number) * 255 + 0.5;
      out[at + i + 1] = (pixels[i + 1] as number) * 255 + 0.5;
      out[at + i + 2] = (pixels[i + 2] as number) * 255 + 0.5;
    }
    out[at + i + 3] = (pixels[i + 3] as number) * 255 + 0.5;
  }
}

function wrapLevels(image: Image, nearest: boolean, srgb: boolean): Uint8Array[] {
  const longest = Math.max(image.width, image.height);
  const tier = Math.min(Math.max(2 ** Math.round(Math.log2(longest)), 256), 2048);
  const same = image.width === tier && image.height === tier;
  const first = same ? image.data : resample(image, tier, nearest, srgb);
  const levels = [first];
  const color = srgb ? srgbToLinear : unit;
  let prev = new Float32Array(tier * tier);
  {
    const size = tier / 2;
    const stride = tier * 4;
    for (let y = 0; y < size; y++) {
      for (let x = 0; x < size; x++) {
        const p = y * 2 * stride + x * 8;
        const q = p + stride;
        const o = (y * size + x) * 4;
        for (let k = 0; k < 4; k++) {
          const table = k === 3 ? unit : color;
          prev[o + k] =
            ((table[first[p + k] as number] as number) +
              (table[first[p + 4 + k] as number] as number) +
              (table[first[q + k] as number] as number) +
              (table[first[q + 4 + k] as number] as number)) /
            4;
        }
      }
    }
  }
  for (let size = tier / 2; ; size /= 2) {
    const bytes = new Uint8Array(size * size * 4);
    encodeInto(prev, srgb, bytes, 0);
    levels.push(bytes);
    if (size === 1) return levels;
    const half = size / 2;
    const next = new Float32Array(half * half * 4);
    const stride = size * 4;
    for (let y = 0; y < half; y++) {
      for (let x = 0; x < half; x++) {
        const p = y * 2 * stride + x * 8;
        const o = (y * half + x) * 4;
        for (let k = 0; k < 4; k++) {
          next[o + k] =
            ((prev[p + k] as number) +
              (prev[p + 4 + k] as number) +
              (prev[p + stride + k] as number) +
              (prev[p + stride + 4 + k] as number)) /
            4;
        }
      }
    }
    prev = next;
  }
}

""" + ts[b:]
write("ts", p, ts)

w = s
a = w.index("/** Level 0 at its Size Tier")
b = w.index("interface BakeTextureOptions")
w = w[:a] + """function wrapLevels(image: Image, nearest: boolean, srgb: boolean): Uint8Array[] {
  const longest = Math.max(image.width, image.height);
  const tier = Math.min(Math.max(2 ** Math.round(Math.log2(longest)), 256), 2048);
  const at = x.alloc(image.data.length);
  new Uint8Array(x.memory.buffer, at, image.data.length).set(image.data);
  const out = x.mip_chain(at, image.width, image.height, tier, nearest ? 1 : 0, srgb ? 1 : 0);
  x.release(at);
  const levels: Uint8Array[] = [];
  let from = out;
  for (let size = tier; size >= 1; size /= 2) {
    levels.push(new Uint8Array(x.memory.buffer, from, size * size * 4).slice());
    from += size * size * 4;
  }
  x.release(out);
  return levels;
}

function decodeImage(bytes: Uint8Array): Image {
  const at = x.alloc(bytes.length);
  new Uint8Array(x.memory.buffer, at, bytes.length).set(bytes);
  const isPng = hasPngSignature(bytes);
  const out = isPng ? x.png_decode(at, bytes.length) : x.jpeg_decode(at, bytes.length);
  x.release(at);
  if (out) {
    const [width, height] = [x.image_width(), x.image_height()];
    const data = new Uint8Array(x.memory.buffer, out, width * height * 4).slice();
    x.release(out);
    return { width, height, data };
  }
  if (isPng) return decodePngImage(bytes);
  const { width, height, data } = jpeg.decode(bytes, { useTArray: true, formatAsRGBA: true });
  return { width, height, data };
}

""" + w[b:]
w = sub(w, "/** Float RGBA with color in linear light", """const tablesAt: number = x.mip_tables();
new Float32Array(x.memory.buffer, tablesAt, 256).set(srgbToLinear);
new Uint8Array(x.memory.buffer, x.mip_srgb(), 65536).set(linearToSrgb);

/** Float RGBA with color in linear light""")
w = sub(w, 'import jpeg from "jpeg-js";', 'import jpeg from "jpeg-js";\nimport { image as x } from "./image-wasm.ts";')
write("wasm", p, w)
g = open(f"{H}wt-wasm/packages/importers/src/geometry-wasm.ts").read()
write("wasm", "importers/src/image-wasm.ts", g.replace("geometry", "image"))
os.system(f"cp {H}wasm/image.wasm {H}wt-wasm/packages/importers/src/")
