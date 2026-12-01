import { createRequire } from "node:module";
const r = createRequire(process.argv[2] + "/package.json");
const { chromium } = r("playwright");
const b = await chromium.launch({ headless: true }); const p = await b.newPage(); await p.goto("about:blank");
console.log("not kept", await p.evaluate(async () => { let n = 0, err; try { for (; n < 600; n++) { const m = new WebAssembly.Memory({ initial: 256, maximum: 65536, shared: true }); new Uint32Array(m.buffer)[0] = 1; if (n % 10 === 0) await 0; } } catch (e) { err = String(e); } return [n, err]; }));
console.log(await p.evaluate(() => { const keep = []; let err; for (let i = 0; i < 3000; i++) { try { keep.push(new WebAssembly.Memory({ initial: 256, maximum: 65536, shared: true })); } catch (e) { err = String(e); break; } } return [keep.length, err, navigator.userAgent]; }));
await b.close();
