import { readFileSync } from "node:fs";
const wasi = { wasi_snapshot_preview1: new Proxy({}, { get: () => () => 52 }) };
const { instance } = await WebAssembly.instantiate(readFileSync(new URL("../wasm/frame.wasm", import.meta.url)), wasi);
const x = instance.exports; x._initialize?.();
const b = new Uint8Array(28e6).map((_, i) => i * 7);
const at = x.alloc(65536);
function wasm(b) {
  x.fnv_reset(); const v = new Uint8Array(x.memory.buffer, at, 65536);
  for (let o = 0; o < b.length; o += 65536) { const s = b.subarray(o, o + 65536); v.set(s); x.fnv_bytes(at, s.length); }
  return (x.fnv_high() >>> 0).toString(16).padStart(8, "0") + (x.fnv_low() >>> 0).toString(16).padStart(8, "0");
}
/** Two 32-bit halves; the low product through 16-bit limbs. */
function ts(b) {
  let lo = 0x84222325 | 0, hi = 0xcbf29ce4 | 0;
  for (let i = 0; i < b.length; i++) {
    lo ^= b[i];
    const a = (lo & 0xffff) * 0x1b3, c = (lo >>> 16) * 0x1b3 + (a >>> 16);
    hi = (Math.imul(hi, 0x1b3) + (lo << 8) + (c >>> 16)) | 0;
    lo = (c << 16) | (a & 0xffff);
  }
  return (hi >>> 0).toString(16).padStart(8, "0") + (lo >>> 0).toString(16).padStart(8, "0");
}
const med = (a) => a.sort((p, q) => p - q)[a.length >> 1];
for (const [n, f] of Object.entries({ ts, wasm })) { const t = []; let d; for (let i = 0; i < 7; i++) { const s = performance.now(); d = f(b); t.push(performance.now() - s); } console.log(n, med(t).toFixed(1), "ms per 28 MB", d); }
