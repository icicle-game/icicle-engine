// Flat Chunks (256 rows) of 100k root Transforms to GlobalTransforms: now's per-row readInto path is 7.2 ms in the App.
import { readFileSync } from "node:fs";
const wasi = { wasi_snapshot_preview1: new Proxy({}, { get: () => () => 52 }) };
const { instance } = await WebAssembly.instantiate(readFileSync(new URL("../wasm/frame.wasm", import.meta.url)), wasi);
const x = instance.exports; x._initialize?.();
const chunks = 391, rows = 256, words = 12;
const T = Array.from({ length: chunks }, () => new Uint32Array(new SharedArrayBuffer(rows * words * 4)));
const G = Array.from({ length: chunks }, () => new Float32Array(new SharedArrayBuffer(rows * words * 4)));
const G2 = Array.from({ length: chunks }, () => new Float32Array(new SharedArrayBuffer(rows * words * 4)));
for (const t of T) { const f = new Float32Array(t.buffer); for (let i = 0; i < rows; i++) { f[i * 12] = i; f[i * 12 + 6] = Math.sin(i); } }
const f32 = new Float32Array(12), u32 = new Uint32Array(f32.buffer);
function ts() {
  for (let c = 0; c < chunks; c++) {
    const t = T[c], g = G[c];
    for (let i = 0; i < rows; i++) {
      const b = i * 12;
      for (let k = 0; k < 7; k++) u32[k] = t[b + k];
      for (let k = 7; k < 11; k++) u32[k] = t[b + k] ^ 0x3f800000;
      const X = f32[4], y = f32[5], z = f32[6], w = f32[7], sx = f32[8], sy = f32[9], sz = f32[10];
      g[b] = (1 - 2 * (y * y + z * z)) * sx; g[b + 1] = 2 * (X * y - w * z) * sy; g[b + 2] = 2 * (X * z + w * y) * sz; g[b + 3] = f32[0];
      g[b + 4] = 2 * (X * y + w * z) * sx; g[b + 5] = (1 - 2 * (X * X + z * z)) * sy; g[b + 6] = 2 * (y * z - w * X) * sz; g[b + 7] = f32[1];
      g[b + 8] = 2 * (X * z - w * y) * sx; g[b + 9] = 2 * (y * z + w * X) * sy; g[b + 10] = (1 - 2 * (X * X + y * y)) * sz; g[b + 11] = f32[2];
    }
  }
}
const inAt = x.alloc(rows * 48), outAt = x.alloc(rows * 48);
const inV = new Uint32Array(x.memory.buffer, inAt, rows * 12), outV = new Float32Array(x.memory.buffer, outAt, rows * 12);
function wasm() {
  for (let c = 0; c < chunks; c++) { inV.set(T[c]); x.local_matrices(inAt, outAt, rows); G2[c].set(outV); }
}
const med = (a) => a.sort((p, q) => p - q)[a.length >> 1];
for (const [n, f] of Object.entries({ ts, wasm })) {
  const t = [];
  for (let i = 0; i < 101; i++) { const s = performance.now(); f(); t.push(performance.now() - s); }
  console.log(n, med(t.slice(20)).toFixed(2), "ms per 100k rows");
}
let diff = 0; for (let c = 0; c < chunks; c++) for (let i = 0; i < G[c].length; i++) if (!Object.is(G[c][i], G2[c][i])) diff++;
console.log("diff", diff);
