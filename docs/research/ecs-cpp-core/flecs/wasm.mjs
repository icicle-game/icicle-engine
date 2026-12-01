import { readFileSync } from "node:fs"; import { WASI } from "node:wasi";
const [load, variant, steps] = process.argv.slice(2);
const wasi = new WASI({ version: "preview1" });
const { instance } = await WebAssembly.instantiate(readFileSync(new URL("bench.wasm", import.meta.url)), wasi.getImportObject());
wasi.initialize(instance);
const x = instance.exports;
const str = (s) => { const b = Buffer.from(s + "\0"), p = x.malloc(b.length); new Uint8Array(x.memory.buffer).set(b, p); return p; };
x.bench_init(str(load), str(variant), 1);
if (steps) { for (let i = 0; i < +steps; i++) x.bench_step(); const p = x.bench_sum(); console.log(...[...new Float64Array(x.memory.buffer, p, 4)].map((v) => Number(v.toPrecision(6)))); process.exit(0); }
const end = performance.now() + 1200; let n = 0; while (performance.now() < end || n < 60) { x.bench_step(); n++; }
const T = []; for (let i = 0; i < 200; i++) { const t = performance.now(); x.bench_step(); T.push(performance.now() - t); }
console.log(T.sort((a, b) => a - b)[100].toFixed(4)); process.exit(0);
