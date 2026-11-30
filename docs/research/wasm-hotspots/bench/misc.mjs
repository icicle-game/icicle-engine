import { readFileSync } from "node:fs";
import { inflateSync } from "node:zlib";
const R = process.env.HOME + "/.cache/icicle-wasm/wt-base";
// 1. exhaustive: the integer YCbCr tables against jpeg-js's doubles
let bad = 0;
const c8 = (a) => (a < 0 ? 0 : a > 255 ? 255 : a);
for (let cb = 0; cb < 256; cb++) for (let cr = 0; cr < 256; cr++) {
  const r = Math.floor(1.402 * (cr - 128)), g = Math.floor(1000 - 0.3441363 * (cb - 128) - 0.71413636 * (cr - 128)) - 1000, b = Math.floor(1.772 * (cb - 128));
  for (let Y = 0; Y < 256; Y++) {
    if (c8(Y + r) !== (c8(Y + 1.402 * (cr - 128)) | 0)) bad++;
    if (c8(Y + g) !== (c8(Y - 0.3441363 * (cb - 128) - 0.71413636 * (cr - 128)) | 0)) bad++;
    if (c8(Y + b) !== (c8(Y + 1.772 * (cb - 128)) | 0)) bad++;
  }
}
console.log("YCbCr mismatches of 50331648:", bad);
// 2. import cache hit
const core = await import(`${R}/packages/core/src/index.ts`);
const cache = await import(`${R}/packages/core/src/import-cache.ts`);
const { gltfImporter, gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } = await import(`${R}/packages/importers/src/index.ts`);
const bytes = new Uint8Array(readFileSync(process.env.HOME + "/.cache/icicle-wasm/data/blob-1m.glb"));
const store = new Map();
const files = { read: async (p) => { const b = store.get(p); if (!b) throw Object.assign(new Error(p), { name: "NotFoundError" }); return b.slice(); }, write: async (p, b) => void store.set(p, b) };
const read = async (p) => { if (p === "a/b.glb") return bytes; throw Object.assign(new Error(p), { name: "NotFoundError" }); };
const inputs = { importer: gltfImporter, read, materialMappers: [gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper], bakedVersion: () => 0, files, warn: console.log };
for (let i = 0; i < 6; i++) { const t = performance.now(); const { cached } = await cache.importCached("a/b.glb", inputs); console.log("importCached 1M tris", cached, (performance.now() - t).toFixed(0), "ms"); }
