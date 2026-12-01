import { Worker, isMainThread, workerData, parentPort } from "node:worker_threads"; import { readFileSync } from "node:fs";
const at = new URL("bench.wasm", import.meta.url).pathname;
const start = (memory) => new WebAssembly.Instance(new WebAssembly.Module(readFileSync(at)), { env: { memory, now: () => performance.now(), fail: (s) => { throw new Error(`status ${s}`); } } }).exports;
if (!isMainThread) { const { memory, th, stack } = workerData; const e = start(memory); e.__stack_pointer.value = stack; parentPort.postMessage(0); e.serve(th); }
else {
  const [load, t, steps] = process.argv.slice(2); const [kind, n, r = 0, k = 1] = load.split(":"); const threads = +t;
  const memory = new WebAssembly.Memory({ initial: 64, maximum: 65536, shared: true }); const e = start(memory);
  const name = e.kindAt(); new Uint8Array(memory.buffer, name, 12).set(new TextEncoder().encode(kind)); e.init(name, +n, +r || 1, +k || 1, threads);
  await Promise.all(Array.from({ length: threads - 1 }, (_, i) => new Promise((ok) => { const base = e.reserve(65536); new Worker(new URL(import.meta.url), { workerData: { memory, th: i + 1, stack: base + 65536 } }).on("message", ok); })));
  if (steps) { for (let i = 0; i < +steps; i++) e.step(); const s = new Float64Array(memory.buffer, e.sums(), 4); console.log([...s].map((x) => Number(x.toPrecision(6))).join(" ")); process.exit(); }
  const end = performance.now() + 1200; let m = 0; while (performance.now() < end || m < 60) { e.step(); m++; }
  const d = []; for (let i = 0; i < 200; i++) { const q = performance.now(); e.step(); d.push(performance.now() - q); } d.sort((a, b) => a - b); if (process.env.SPLIT) console.error("move", (e.split(0) / (m + 200)).toFixed(4), "place", (e.split(1) / (m + 200)).toFixed(4)); console.log(d[100].toFixed(4)); process.exit();
}
