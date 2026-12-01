import { readFileSync } from "node:fs"; import { WASI } from "node:wasi";
const [kind, n, rows] = process.argv[2].split(":"); const check = +process.argv[3] || 0;
const wasi = new WASI({ version: "preview1" });
const { instance } = await WebAssembly.instantiate(readFileSync(new URL("ext.wasm", import.meta.url)), wasi.getImportObject());
wasi.initialize(instance); const x = instance.exports; x.x_init();
const out = x.x_out() >> 2, cm = x.x_cmds() >> 2; let F, I, at = 0;
const views = () => { if (!F || F.buffer !== x.memory.buffer) { F = new Float32Array(x.memory.buffer); I = new Int32Array(x.memory.buffer); } }; views();
const T = new Float32Array([0,0,0,0, 0,0,0,1, 1,1,1,0]);
const spawn = (tx, ty, vx, bits) => { const p = cm + at; I[p] = 1; I[p + 1] = bits; F.set(T, p + 2); F[p + 2] = tx; F[p + 3] = ty; F[p + 14] = vx; F[p + 15] = 1; F[p + 16] = 0; at += 17; };
const flush = () => { x.x_run(at); at = 0; views(); };
const A = kind === "flat" ? 1 : +n, R = kind === "flat" ? +n : +rows;
const cmdK = process.argv[2].split(":")[3];
const all = () => { for (let i = 0; i < A; i++) for (let j = 0; j < R; j++) { spawn(j, i, i % 7, kind === "flat" ? 0 : i); if (at > 3900000) flush(); } };
all(); flush();
let ctr = 0;
const step = () => {
  let c;
  x.x_begin(0);
  while ((c = x.x_next())) { let a = I[out] >> 2, b = I[out + 1] >> 2; for (let i = 0; i < c; i++, a += 12, b += 3) { F[a] += F[b] * 0.016; F[a + 1] += F[b + 1] * 0.016; } }
  if (kind === "cmd" || kind === "tog" || kind === "some") {
    x.x_begin(2);
    while ((c = x.x_next())) { const e = I[out + 2] >> 2, v = I[out] >> 2;
      for (let i = 0; i < c; i++) { const lo = I[e + 2 * i], hi = I[e + 2 * i + 1];
        if (kind === "some") { if (ctr++ % +cmdK) continue; I[cm + at] = 0; I[cm + at + 1] = lo; I[cm + at + 2] = hi; at += 3; spawn(0, 0, F[v + 3 * i], (F[v + 3 * i] * 40) | 0); }
        else { I[cm + at] = kind === "tog" ? 2 : 0; I[cm + at + 1] = lo; I[cm + at + 2] = hi; at += 3; } } }
    if (kind === "cmd") all();
    flush();
  }
  x.x_begin(1);
  while ((c = x.x_next())) { let t = I[out] >> 2, g = I[out + 1] >> 2;
    for (let i = 0; i < c; i++, t += 12, g += 12) {
      const qx = F[t + 4], qy = F[t + 5], qz = F[t + 6], qw = F[t + 7], a = F[t + 8], b = F[t + 9], d = F[t + 10];
      F[g] = (1 - 2 * (qy * qy + qz * qz)) * a; F[g + 1] = 2 * (qx * qy - qw * qz) * b; F[g + 2] = 2 * (qx * qz + qw * qy) * d; F[g + 3] = F[t];
      F[g + 4] = 2 * (qx * qy + qw * qz) * a; F[g + 5] = (1 - 2 * (qx * qx + qz * qz)) * b; F[g + 6] = 2 * (qy * qz - qw * qx) * d; F[g + 7] = F[t + 1];
      F[g + 8] = 2 * (qx * qz - qw * qy) * a; F[g + 9] = 2 * (qy * qz + qw * qx) * b; F[g + 10] = (1 - 2 * (qx * qx + qy * qy)) * d; F[g + 11] = F[t + 2];
    } }
};
if (check) { for (let i = 0; i < check; i++) step(); const s = [0, 0, 0, 0]; let c; x.x_begin(1); while ((c = x.x_next())) for (let i = 0; i < c; i++) { const g = (I[out + 1] >> 2) + 12 * i; s[0]++; s[1] += F[g + 3]; s[2] += F[g + 7]; s[3] += F[g] + F[g + 5] + F[g + 10]; } console.log(...s.map((v) => Number(v.toPrecision(6)))); process.exit(); }
const end = performance.now() + 1200; let k = 0; while (performance.now() < end || k < 60) { step(); k++; }
const D = []; for (let i = 0; i < 200; i++) { const t = performance.now(); step(); D.push(performance.now() - t); }
console.log(D.sort((a, b) => a - b)[100].toFixed(4)); process.exit();
